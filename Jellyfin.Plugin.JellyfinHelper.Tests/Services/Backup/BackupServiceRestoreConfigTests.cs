using System.Reflection;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Backup;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Backup;

/// <summary>
///     Focused tests for the RestoreBackup + RestoreConfiguration path when IsInitialized returns true - this exercises the full config-restore pipeline that the existing tests deliberately skip (they set IsInitialized = false so only the file I/O paths run).
/// </summary>
public sealed class BackupServiceRestoreConfigTests : IDisposable
{
    private readonly string _tempDir;
    private readonly Jellyfin.Plugin.JellyfinHelper.Services.Security.ISecretProtector _secretProtector
        = TestMockFactory.CreateSecretProtector();

    public BackupServiceRestoreConfigTests()
    {
        _tempDir = Path.Join(Path.GetTempPath(), "jfh-backup-restore-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }

        GC.SuppressFinalize(this);
    }

    private (BackupService Service, PluginConfiguration LiveConfig, Mock<IPluginConfigurationService> ConfigMock)
        CreateServiceWithInitializedConfig()
    {
        var liveConfig = new PluginConfiguration();
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0-test");
        // Wire ReadAndMutate to invoke the callback on liveConfig so tests can assert
        // field values after restore without hitting the real SaveConfiguration path.
        TestMockFactory.SetupReadAndMutate(configMock, liveConfig);

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object,
            growthTimeline: null,
            secretProtector: _secretProtector);

        return (service, liveConfig, configMock);
    }

    private static BackupData MakeMinimalValidBackup(bool useTrash = true)
    {
        return new BackupData
        {
            BackupVersion = 1,
            CreatedAt = DateTime.UtcNow,
            PluginVersion = "1.0.0",
            Language = "en",
            ExcludedLibraries = "Movies,TV",
            OrphanMinAgeDays = 7,
            PluginLogLevel = "INFO",
            TrickplayTaskMode = "Activate",
            EmptyMediaFolderTaskMode = "Activate",
            OrphanedSubtitleTaskMode = "DryRun",
            LinkRepairTaskMode = "DryRun",
            SeerrCleanupTaskMode = "DryRun",
            RecommendationsTaskMode = "Activate",
            SeerrUrl = "https://seerr.example.com",
            SeerrApiKey = "test-key",
            SeerrCleanupAgeDays = 30,
            UseTrash = useTrash,
            TrashFolderPath = ".trash",
            TrashRetentionDays = 14,
            SyncRecommendationsToPlaylist = true,
            DiscoveryUserAccessEnabled = true
        };
    }

    [Fact]
    public void RestoreBackup_InitializedConfig_RestoresAllScalarFields()
    {
        var (service, liveConfig, configMock) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();

        var summary = service.RestoreBackup(backup);

        Assert.True(summary.ConfigurationRestored);
        Assert.Equal("en", liveConfig.Language);
        Assert.Equal("Movies,TV", liveConfig.ExcludedLibraries);
        Assert.Equal(7, liveConfig.OrphanMinAgeDays);
        Assert.Equal("INFO", liveConfig.PluginLogLevel);
        Assert.Equal(TaskMode.Activate, liveConfig.TrickplayTaskMode);
        Assert.Equal(TaskMode.Activate, liveConfig.EmptyMediaFolderTaskMode);
        Assert.Equal(TaskMode.DryRun, liveConfig.OrphanedSubtitleTaskMode);
        Assert.Equal(TaskMode.DryRun, liveConfig.LinkRepairTaskMode);
        Assert.Equal(TaskMode.DryRun, liveConfig.SeerrCleanupTaskMode);
        Assert.Equal(TaskMode.Activate, liveConfig.RecommendationsTaskMode);
        Assert.Equal("https://seerr.example.com", liveConfig.SeerrUrl);
        Assert.Equal("test-key", _secretProtector.Unprotect(liveConfig.SeerrApiKey));
        Assert.Equal(30, liveConfig.SeerrCleanupAgeDays);
        Assert.True(liveConfig.UseTrash);
        Assert.Equal(".trash", liveConfig.TrashFolderPath);
        Assert.Equal(14, liveConfig.TrashRetentionDays);
        Assert.True(liveConfig.SyncRecommendationsToPlaylist);
        Assert.True(liveConfig.DiscoveryUserAccessEnabled);

        configMock.Verify(c => c.ReadAndMutate(It.IsAny<Action<PluginConfiguration>>()), Times.Once);
    }

    [Fact]
    public void RestoreBackup_InvalidLanguage_FallsBackToEnglish()
    {
        // BUG GUARD: If the persisted language is corrupted or from a newer version that introduced language codes the current version doesn't know, the plugin must NOT apply the untrusted value - it must fall back to "en" to keep the UI usable.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.Language = "klingon-KL";

        service.RestoreBackup(backup);

        Assert.Equal("en", liveConfig.Language);
    }

    [Fact]
    public void RestoreBackup_InvalidLogLevel_FallsBackToInfo()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.PluginLogLevel = "TRACE"; // Not a supported level

        service.RestoreBackup(backup);

        Assert.Equal("INFO", liveConfig.PluginLogLevel);
    }

    [Fact]
    public void RestoreBackup_NegativeOrphanMinAge_IsClampedToZero()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.OrphanMinAgeDays = -100;

        service.RestoreBackup(backup);

        Assert.Equal(0, liveConfig.OrphanMinAgeDays);
    }

    [Fact]
    public void RestoreBackup_ExcessiveOrphanMinAge_IsClampedToMax()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.OrphanMinAgeDays = 99999;

        service.RestoreBackup(backup);

        Assert.Equal(BackupValidator.MaxRetentionDays, liveConfig.OrphanMinAgeDays);
    }

    [Fact]
    public void RestoreBackup_NegativeTrashRetention_IsClampedToZero()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.TrashRetentionDays = -50;

        service.RestoreBackup(backup);

        Assert.Equal(0, liveConfig.TrashRetentionDays);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void RestoreBackup_EmptyOrWhitespaceTrashFolderPath_UsesDefault(string trashPath)
    {
        // BUG GUARD: If the persisted trash path is missing/blank, RestoreConfiguration must inject the sensible default ".jellyfin-trash" - leaving it empty would break subsequent trash operations that assume a valid folder name.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.TrashFolderPath = trashPath;

        service.RestoreBackup(backup);

        Assert.Equal(".jellyfin-trash", liveConfig.TrashFolderPath);
    }

    [Theory]
    [InlineData("../../etc", ".jellyfin-trash")]
    [InlineData(".custom-trash", ".custom-trash")]
    public void RestoreBackup_TrashOff_DefangsTraversalButPreservesLegitimateRelative(string backupPath, string expected)
    {
        // AUDIT GUARD (backup-01): with UseTrash=false a traversal path must be defanged to the
        // default so it can never reach live config, while a legitimate relative custom path
        // (neither traversal nor sensitive) survives unchanged.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup(useTrash: false);
        backup.TrashFolderPath = backupPath;

        service.RestoreBackup(backup);

        Assert.Equal(expected, liveConfig.TrashFolderPath);
    }

    [Fact]
    public void RestoreBackup_TrashOff_DefangsAbsolutePath()
    {
        // AUDIT GUARD (backup-01): a sensitive absolute system path with UseTrash=false must be defanged to the default rather than persisted into live config.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup(useTrash: false);
        backup.TrashFolderPath = OperatingSystem.IsWindows() ? "C:\\Windows" : "/etc";

        service.RestoreBackup(backup);

        Assert.Equal(".jellyfin-trash", liveConfig.TrashFolderPath);
    }

    [Fact]
    public void RestoreBackup_UnknownTaskMode_DefaultsToDryRun()
    {
        // BUG GUARD: unknown task mode strings must fall back to DryRun (safe default) rather than throw or corrupt the enum.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.TrickplayTaskMode = "MaliciousMode";
        backup.EmptyMediaFolderTaskMode = "AlsoBad";
        backup.OrphanedSubtitleTaskMode = "";
        backup.LinkRepairTaskMode = null!;

        service.RestoreBackup(backup);

        Assert.Equal(TaskMode.DryRun, liveConfig.TrickplayTaskMode);
        Assert.Equal(TaskMode.DryRun, liveConfig.EmptyMediaFolderTaskMode);
        Assert.Equal(TaskMode.DryRun, liveConfig.OrphanedSubtitleTaskMode);
        Assert.Equal(TaskMode.DryRun, liveConfig.LinkRepairTaskMode);
    }

    [Fact]
    public void RestoreBackup_EmptySeerrCleanupTaskMode_DefaultsToDeactivate()
    {
        // SeerrCleanupTaskMode intentionally falls back to Deactivate (not DryRun) because enabling cleanup by default on a fresh restore could permanently delete Seerr requests the admin has not reviewed.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.SeerrCleanupTaskMode = "";

        service.RestoreBackup(backup);

        Assert.Equal(TaskMode.Deactivate, liveConfig.SeerrCleanupTaskMode);
    }

    [Fact]
    public void RestoreBackup_UnknownTaskMode_LogsWarning()
    {
        // A non-empty but unparseable task mode is a corrupted/crafted value the operator should see - it must emit an audit warning naming the offending value, not silently fall back.
        var pluginLogMock = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService>();
        var liveConfig = new PluginConfiguration();
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        TestMockFactory.SetupReadAndMutate(configMock, liveConfig);

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            pluginLogMock.Object,
            TestMockFactory.CreateLogger<BackupService>().Object);

        var backup = MakeMinimalValidBackup();
        backup.TrickplayTaskMode = "MaliciousMode";

        service.RestoreBackup(backup);

        pluginLogMock.Verify(
            p => p.LogWarning(
                "Backup",
                It.Is<string>(msg => msg.Contains("MaliciousMode", StringComparison.Ordinal)
                                     && msg.Contains("not a valid task mode", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Microsoft.Extensions.Logging.ILogger?>()),
            Times.AtLeastOnce);
    }

    [Fact]
    public void RestoreBackup_EmptyTaskMode_DoesNotLogWarning()
    {
        // An empty task mode is a legitimate "use the safe default" case (e.g. a field an older
        // export omitted) - it must NOT trigger the invalid-value audit warning.
        var pluginLogMock = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService>();
        var liveConfig = new PluginConfiguration();
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        TestMockFactory.SetupReadAndMutate(configMock, liveConfig);

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            pluginLogMock.Object,
            TestMockFactory.CreateLogger<BackupService>().Object);

        var backup = MakeMinimalValidBackup();
        backup.OrphanedSubtitleTaskMode = string.Empty;

        service.RestoreBackup(backup);

        pluginLogMock.Verify(
            p => p.LogWarning(
                "Backup",
                It.Is<string>(msg => msg.Contains("not a valid task mode", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Microsoft.Extensions.Logging.ILogger?>()),
            Times.Never);
    }

    [Fact]
    public void RestoreBackup_LowercaseTaskMode_ParsedCaseInsensitively()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.TrickplayTaskMode = "dryrun";
        backup.EmptyMediaFolderTaskMode = "ACTIVATE";
        backup.LinkRepairTaskMode = "Deactivate";

        service.RestoreBackup(backup);

        Assert.Equal(TaskMode.DryRun, liveConfig.TrickplayTaskMode);
        Assert.Equal(TaskMode.Activate, liveConfig.EmptyMediaFolderTaskMode);
        Assert.Equal(TaskMode.Deactivate, liveConfig.LinkRepairTaskMode);
    }

    [Fact]
    public void RestoreBackup_NonZeroSeerrCleanupAgeDays_OverwritesLiveValue()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrCleanupAgeDays = 45;
        var backup = MakeMinimalValidBackup();
        backup.SeerrCleanupAgeDays = 20;

        service.RestoreBackup(backup);

        Assert.Equal(20, liveConfig.SeerrCleanupAgeDays);
    }

    [Fact]
    public void RestoreBackup_EmptySeerrUrlInBackup_PreservesLiveUrl()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrUrl = "https://live.seerr.example.com";
        var backup = MakeMinimalValidBackup();
        backup.SeerrUrl = string.Empty;

        service.RestoreBackup(backup);

        Assert.Equal("https://live.seerr.example.com", liveConfig.SeerrUrl);
    }

    [Fact]
    public void RestoreBackup_NonEmptySeerrUrl_OverwritesLiveUrl()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrUrl = "https://old.seerr.example.com";
        var backup = MakeMinimalValidBackup();
        backup.SeerrUrl = "https://new.seerr.example.com";

        service.RestoreBackup(backup);

        Assert.Equal("https://new.seerr.example.com", liveConfig.SeerrUrl);
    }

    [Fact]
    public void RestoreBackup_EmptyArrApiKeyInBackup_PreservesLiveKey()
    {
        // When the backup has an empty key for a named instance that already has a key
        // configured live, the live key must be preserved - not wiped.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.RadarrInstances.Add(new ArrInstanceConfig
        { Name = "R1", Url = "http://r:7878", ApiKey = "live-key" });
        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Add(new BackupArrInstance
        { Name = "R1", Url = "http://r:7878", ApiKey = string.Empty });

        service.RestoreBackup(backup);

        var radarrInstance = Assert.Single(liveConfig.RadarrInstances);
        Assert.Equal("live-key", _secretProtector.Unprotect(radarrInstance.ApiKey));
    }

    [Fact]
    public void RestoreBackup_EmptySonarrApiKeyInBackup_PreservesLiveKey()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SonarrInstances.Add(new ArrInstanceConfig
        { Name = "S1", Url = "http://s:8989", ApiKey = "sonarr-live-key" });
        var backup = MakeMinimalValidBackup();
        backup.SonarrInstances.Add(new BackupArrInstance
        { Name = "S1", Url = "http://s:8989", ApiKey = string.Empty });

        service.RestoreBackup(backup);

        var sonarrInstance = Assert.Single(liveConfig.SonarrInstances);
        Assert.Equal("sonarr-live-key", _secretProtector.Unprotect(sonarrInstance.ApiKey));
    }

    [Fact]
    public void CreateBackup_ArrInstanceLibraries_SurviveFullRestoreCycle()
    {
        // A library assignment set on a live instance must survive CreateBackup -> RestoreArrInstances.
        var sourceConfig = new PluginConfiguration();
        sourceConfig.RadarrInstances.Add(new ArrInstanceConfig
        { Name = "R1", Url = "http://r:7878", ApiKey = "rk", Libraries = "Movies 4K" });
        var sourceMock = new Mock<IPluginConfigurationService>();
        sourceMock.Setup(c => c.GetConfiguration()).Returns(sourceConfig);
        sourceMock.Setup(c => c.IsInitialized).Returns(true);
        sourceMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        var exporter = new BackupService(
            _tempDir,
            sourceMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object);

        var backup = exporter.CreateBackup(includeSecrets: true);

        Assert.Equal("Movies 4K", backup.RadarrInstances[0].Libraries);

        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        service.RestoreBackup(backup);

        var liveConfigRadarrInstance = Assert.Single(liveConfig.RadarrInstances);
        Assert.Equal("Movies 4K", liveConfigRadarrInstance.Libraries);
    }

    [Fact]
    public void CreateBackup_ArrSkipCertValidation_SurvivesFullRestoreCycle()
    {
        // The per-instance TLS bypass must survive CreateBackup -> RestoreArrInstances,
        // or a restore silently re-enables validation and breaks private-CA setups.
        var sourceConfig = new PluginConfiguration();
        sourceConfig.RadarrInstances.Add(new ArrInstanceConfig
        { Name = "R1", Url = "https://r:7878", ApiKey = "rk", SkipCertificateValidation = true });
        var sourceMock = new Mock<IPluginConfigurationService>();
        sourceMock.Setup(c => c.GetConfiguration()).Returns(sourceConfig);
        sourceMock.Setup(c => c.IsInitialized).Returns(true);
        sourceMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        var exporter = new BackupService(
            _tempDir,
            sourceMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object);

        var backup = exporter.CreateBackup(includeSecrets: true);

        Assert.True(backup.RadarrInstances[0].SkipCertificateValidation);

        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        service.RestoreBackup(backup);

        var liveConfigRadarrInstance = Assert.Single(liveConfig.RadarrInstances);
        Assert.True(liveConfigRadarrInstance.SkipCertificateValidation);
    }

    [Fact]
    public void RestoreArrInstances_AbsentSkipCertValidation_PreservesMatchingLiveValue()
    {
        // An older backup has no skipCertificateValidation field (null). The restore must keep the
        // matching live instance's setting instead of forcing validation back on and breaking a
        // working private-CA Arr connection.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.RadarrInstances.Add(new ArrInstanceConfig
        { Name = "R1", Url = "https://r:7878", ApiKey = "live-key", SkipCertificateValidation = true });

        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Add(new BackupArrInstance
        {
            Name = "R1",
            Url = "https://r:7878",
            ApiKey = "backup-key",
            Libraries = "Movies",
            SkipCertificateValidation = null
        });

        service.RestoreBackup(backup);

        var liveConfigRadarrInstance = Assert.Single(liveConfig.RadarrInstances);
        Assert.True(liveConfigRadarrInstance.SkipCertificateValidation);
    }

    [Fact]
    public void RestoreArrInstances_ExplicitFalseSkipCertValidation_OverridesLiveTrue()
    {
        // An explicit false in the backup is a real choice and must win over a live true - the
        // absent-guard only applies when the field is null, never when it was deliberately set.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.RadarrInstances.Add(new ArrInstanceConfig
        { Name = "R1", Url = "https://r:7878", ApiKey = "live-key", SkipCertificateValidation = true });

        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Add(new BackupArrInstance
        {
            Name = "R1",
            Url = "https://r:7878",
            ApiKey = "backup-key",
            Libraries = "Movies",
            SkipCertificateValidation = false
        });

        service.RestoreBackup(backup);

        var liveConfigRadarrInstance = Assert.Single(liveConfig.RadarrInstances);
        Assert.False(liveConfigRadarrInstance.SkipCertificateValidation);
    }

    [Fact]
    public void RestoreArrInstances_UnchangedBypass_DoesNotLogEnablingWarning()
    {
        // Restoring an already-bypassed instance unchanged must not claim the restore is "enabling" the
        // bypass - the audit warning only applies when the restore actually flips validation off.
        var pluginLogMock = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService>();
        var liveConfig = new PluginConfiguration();
        liveConfig.RadarrInstances.Add(new ArrInstanceConfig
        { Name = "R1", Url = "https://r:7878", ApiKey = "live-key", SkipCertificateValidation = true });
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        TestMockFactory.SetupReadAndMutate(configMock, liveConfig);

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            pluginLogMock.Object,
            TestMockFactory.CreateLogger<BackupService>().Object);

        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Add(new BackupArrInstance
        { Name = "R1", Url = "https://r:7878", ApiKey = "backup-key", Libraries = "Movies", SkipCertificateValidation = true });

        service.RestoreBackup(backup);

        Assert.True(liveConfig.RadarrInstances[0].SkipCertificateValidation);
        pluginLogMock.Verify(
            p => p.LogWarning(
                "Backup",
                It.Is<string>(msg => msg.Contains("enabling TLS certificate validation bypass", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Microsoft.Extensions.Logging.ILogger?>()),
            Times.Never);
    }

    [Fact]
    public void RestoreArrInstances_NewlyEnabledBypass_LogsEnablingWarning()
    {
        // Flipping an instance from validated to bypassed is exactly the case the audit warning exists for.
        var pluginLogMock = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService>();
        var liveConfig = new PluginConfiguration();
        liveConfig.RadarrInstances.Add(new ArrInstanceConfig
        { Name = "R1", Url = "https://r:7878", ApiKey = "live-key", SkipCertificateValidation = false });
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        TestMockFactory.SetupReadAndMutate(configMock, liveConfig);

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            pluginLogMock.Object,
            TestMockFactory.CreateLogger<BackupService>().Object);

        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Add(new BackupArrInstance
        { Name = "R1", Url = "https://r:7878", ApiKey = "backup-key", Libraries = "Movies", SkipCertificateValidation = true });

        service.RestoreBackup(backup);

        Assert.True(liveConfig.RadarrInstances[0].SkipCertificateValidation);
        pluginLogMock.Verify(
            p => p.LogWarning(
                "Backup",
                It.Is<string>(msg => msg.Contains("enabling TLS certificate validation bypass", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Microsoft.Extensions.Logging.ILogger?>()),
            Times.AtLeastOnce);
    }

    public static TheoryData<int, int> SeerrCleanupAgeDaysApplyClampCases() => new()
    {
        { 0, 0 },
        { 99999, BackupValidator.MaxRetentionDays },
    };

    [Theory]
    [MemberData(nameof(SeerrCleanupAgeDaysApplyClampCases))]
    public void RestoreBackup_SeerrCleanupAgeDays_AppliesOrClamps(int backupValue, int expected)
    {
        // Zero is a valid "immediate cleanup" value that must be applied; a value beyond
        // MaxRetentionDays must be clamped rather than silently accepted.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrCleanupAgeDays = 45;
        var backup = MakeMinimalValidBackup();
        backup.SeerrCleanupAgeDays = backupValue;

        service.RestoreBackup(backup);

        Assert.Equal(expected, liveConfig.SeerrCleanupAgeDays);
    }

    [Fact]
    public void RestoreBackup_NullSeerrCleanupAgeDays_PreservesLiveValue()
    {
        // null in the backup payload means "field absent" (e.g. exported by an older
        // plugin version). The live value must be left untouched.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrCleanupAgeDays = 45;
        var backup = MakeMinimalValidBackup();
        backup.SeerrCleanupAgeDays = null; // absent -> leave live value unchanged

        service.RestoreBackup(backup);

        Assert.Equal(45, liveConfig.SeerrCleanupAgeDays);
    }

    [Fact]
    public void RestoreBackup_SeerrSkipCertValidation_AppliesAndPreserves()
    {
        // A present value is applied; an absent (old-backup) value must not silently
        // re-enable validation on a working private-CA setup.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.SeerrSkipCertificateValidation = true;

        service.RestoreBackup(backup);

        Assert.True(liveConfig.SeerrSkipCertificateValidation);

        backup.SeerrSkipCertificateValidation = null; // absent -> leave live value unchanged
        liveConfig.SeerrSkipCertificateValidation = true;

        service.RestoreBackup(backup);

        Assert.True(liveConfig.SeerrSkipCertificateValidation);
    }

    [Fact]
    public void RestoreBackup_ArrInstances_ClearedBeforeReplacement()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.RadarrInstances.Add(new ArrInstanceConfig { Name = "OldRadarr", Url = "http://old", ApiKey = "old" });
        liveConfig.SonarrInstances.Add(new ArrInstanceConfig { Name = "OldSonarr", Url = "http://old", ApiKey = "old" });

        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Add(new BackupArrInstance { Name = "NewRadarr", Url = "http://new", ApiKey = "new" });
        backup.SonarrInstances.Add(new BackupArrInstance { Name = "NewSonarr", Url = "http://new", ApiKey = "new" });

        service.RestoreBackup(backup);

        var liveConfigRadarrInstance = Assert.Single(liveConfig.RadarrInstances);
        Assert.Equal("NewRadarr", liveConfigRadarrInstance.Name);
        Assert.DoesNotContain(liveConfig.RadarrInstances, i => i.Name == "OldRadarr");
        var liveConfigSonarrInstance = Assert.Single(liveConfig.SonarrInstances);
        Assert.Equal("NewSonarr", liveConfigSonarrInstance.Name);
    }

    [Fact]
    public void RestoreBackup_ArrInstances_TruncatedToMaxCount()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Clear();
        for (var i = 0; i < BackupValidator.MaxArrInstances + 5; i++)
        {
            backup.RadarrInstances.Add(new BackupArrInstance
            {
                Name = $"R{i}",
                Url = $"http://r{i}",
                ApiKey = $"k{i}"
            });
        }

        service.RestoreBackup(backup);

        Assert.Equal(BackupValidator.MaxArrInstances, liveConfig.RadarrInstances.Count);
    }

    [Fact]
    public void RestoreBackup_LongArrInstanceFields_AreTruncated()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Clear();
        backup.RadarrInstances.Add(new BackupArrInstance
        {
            Name = new string('N', BackupValidator.MaxInstanceNameLength + 200),
            Url = new string('U', BackupValidator.MaxUrlLength + 200),
            ApiKey = new string('K', BackupValidator.MaxApiKeyLength + 200)
        });

        service.RestoreBackup(backup);

        var instance = Assert.Single(liveConfig.RadarrInstances);
        Assert.Equal(BackupValidator.MaxInstanceNameLength, instance.Name.Length);
        Assert.Equal(BackupValidator.MaxUrlLength, instance.Url.Length);
        Assert.Equal(BackupValidator.MaxApiKeyLength, _secretProtector.Unprotect(instance.ApiKey).Length);
    }

    [Fact]
    public void RestoreBackup_LongValidSeerrUrl_IsTruncated()
    {
        // A long but valid http(s) URL must be truncated to MaxUrlLength and applied.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        // Build a URL that is valid http but exceeds MaxUrlLength via a long path segment.
        backup.SeerrUrl = "https://seerr.example.com/" + new string('s', BackupValidator.MaxUrlLength);
        backup.SeerrApiKey = new string('A', BackupValidator.MaxApiKeyLength + 500);

        service.RestoreBackup(backup);

        Assert.Equal(BackupValidator.MaxUrlLength, liveConfig.SeerrUrl.Length);
        Assert.Equal(BackupValidator.MaxApiKeyLength, _secretProtector.Unprotect(liveConfig.SeerrApiKey).Length);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://attacker.example.com")]
    public void RestoreBackup_InvalidSchemeSeerrUrl_IsSkipped(string badUrl)
    {
        // SEC-3: a non-http(s) URL in the backup (e.g. crafted file:// or ftp://)
        // must NOT be written to config. The live value must remain unchanged.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrUrl = "https://live.example.com";
        var backup = MakeMinimalValidBackup();
        backup.SeerrUrl = badUrl;

        service.RestoreBackup(backup);

        Assert.Equal("https://live.example.com", liveConfig.SeerrUrl);
    }

    [Fact]
    public void RestoreBackup_UninitializedConfig_SkipsConfigButRestoresFiles()
    {
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.IsInitialized).Returns(false);

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object,
            growthTimeline: null,
            secretProtector: _secretProtector);

        var backup = MakeMinimalValidBackup();

        var summary = service.RestoreBackup(backup);

        Assert.False(summary.ConfigurationRestored);
        configMock.Verify(c => c.ReadAndMutate(It.IsAny<Action<PluginConfiguration>>()), Times.Never);
    }

    [Fact]
    public void RestoreBackup_NullBackup_Throws()
    {
        var (service, _, _) = CreateServiceWithInitializedConfig();
        Assert.Throws<ArgumentNullException>(() => service.RestoreBackup(null!));
    }

    [Fact]
    public void CreateBackup_SeerrApiKey_IsIncludedInExport()
    {
        // API keys are now exported so that a backup/restore round-trip preserves credentials. The ContainsSecrets flag is set to true so the UI/caller can warn the user to store the file securely.
        var liveConfig = new PluginConfiguration { SeerrApiKey = "real-secret-key" };
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object,
            growthTimeline: null,
            secretProtector: _secretProtector);

        var backup = service.CreateBackup(includeSecrets: true);

        Assert.Equal("real-secret-key", backup.SeerrApiKey);
        Assert.True(backup.ContainsSecrets);
    }

    [Fact]
    public void CreateBackup_ArrInstanceApiKeys_AreIncludedInExport()
    {
        // Same rationale - Radarr/Sonarr keys must be included for a lossless round-trip.
        var liveConfig = new PluginConfiguration();
        liveConfig.RadarrInstances.Add(new ArrInstanceConfig
        { Name = "R1", Url = "http://r:7878", ApiKey = "radarr-secret" });
        liveConfig.SonarrInstances.Add(new ArrInstanceConfig
        { Name = "S1", Url = "http://s:8989", ApiKey = "sonarr-secret" });

        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object,
            growthTimeline: null,
            secretProtector: _secretProtector);

        var backup = service.CreateBackup(includeSecrets: true);

        Assert.All(backup.RadarrInstances, i => Assert.Equal("radarr-secret", i.ApiKey));
        Assert.All(backup.SonarrInstances, i => Assert.Equal("sonarr-secret", i.ApiKey));
        Assert.True(backup.ContainsSecrets);
    }

    [Fact]
    public void RestoreBackup_EmptySeerrApiKeyInBackup_PreservesLiveKey()
    {
        // Empty SeerrApiKey in the backup (normal case - key was omitted on export)
        // must leave whatever key is already configured on the server untouched.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrApiKey = "live-key-must-survive";
        var backup = MakeMinimalValidBackup();
        backup.SeerrApiKey = string.Empty;

        service.RestoreBackup(backup);

        Assert.Equal("live-key-must-survive", _secretProtector.Unprotect(liveConfig.SeerrApiKey));
    }

    [Fact]
    public void RestoreBackup_NonEmptySeerrApiKeyInBackup_OverwritesLiveKey()
    {
        // A non-empty SeerrApiKey in the backup (e.g. a manually-crafted import) must
        // be applied - the operator chose to restore credentials explicitly.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrApiKey = "old-live-key";
        var backup = MakeMinimalValidBackup();
        backup.SeerrApiKey = "new-key-from-backup";

        service.RestoreBackup(backup);

        Assert.Equal("new-key-from-backup", _secretProtector.Unprotect(liveConfig.SeerrApiKey));
    }

    [Fact]
    public void RestoreBackup_EmptyArrApiKeyInBackup_PreservesEmptyKey()
    {
        // Arr instance restored from a normal export has empty ApiKey - the empty
        // value is stored as-is (there is no existing live key for a newly-added instance).
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Add(new BackupArrInstance
        { Name = "R1", Url = "http://r:7878", ApiKey = string.Empty });

        service.RestoreBackup(backup);

        var liveConfigRadarrInstance = Assert.Single(liveConfig.RadarrInstances);
        Assert.Equal(string.Empty, liveConfigRadarrInstance.ApiKey);
    }

    [Fact]
    public void RestoreBackup_NonEmptySeerrApiKey_EmitsAuditWarning()
    {
        // BUG GUARD: silently overwriting credentials from a backup file with no log entry makes it impossible to audit.
        var pluginLogMock = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService>();
        var liveConfig = new PluginConfiguration();
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        TestMockFactory.SetupReadAndMutate(configMock, liveConfig);

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            pluginLogMock.Object,
            TestMockFactory.CreateLogger<BackupService>().Object);

        var backup = MakeMinimalValidBackup();
        backup.SeerrApiKey = "overwriting-key"; // differs from liveConfig.SeerrApiKey ("")

        service.RestoreBackup(backup);

        pluginLogMock.Verify(
            p => p.LogWarning(
                "Backup",
                It.Is<string>(msg => msg.Contains("Seerr", StringComparison.OrdinalIgnoreCase)
                                     && msg.Contains("API key", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<Exception?>(),
                It.IsAny<Microsoft.Extensions.Logging.ILogger?>()),
            Times.Once);
    }

    [Fact]
    public void RestoreBackup_EmptySeerrApiKey_NoAuditWarning()
    {
        // When the backup has an empty key (normal export case) no audit warning
        // should fire - there is nothing being overwritten.
        var pluginLogMock = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService>();
        var liveConfig = new PluginConfiguration();
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        TestMockFactory.SetupReadAndMutate(configMock, liveConfig);

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            pluginLogMock.Object,
            TestMockFactory.CreateLogger<BackupService>().Object);

        var backup = MakeMinimalValidBackup();
        backup.SeerrApiKey = string.Empty;

        service.RestoreBackup(backup);

        pluginLogMock.Verify(
            p => p.LogWarning(
                "Backup",
                It.Is<string>(msg => msg.Contains("Seerr", StringComparison.OrdinalIgnoreCase)
                                     && msg.Contains("API key", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<Exception?>(),
                It.IsAny<Microsoft.Extensions.Logging.ILogger?>()),
            Times.Never);
    }

    [Fact]
    public void RestoreConfig_SeerrApiKey_WithinCap_RoundTripsWithoutTruncationOrSpuriousWarning()
    {
        // Keys up to the aligned cap (512) must round-trip intact: an identical stored and backup key
        // reports no credentials change, and the restored value is the full key, not a truncated form.
        var key = new string('x', 250);

        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrApiKey = key;
        liveConfig.SeerrUrl = "https://seerr.example.com";

        var backup = MakeMinimalValidBackup();
        backup.SeerrApiKey = key;

        var summary = service.RestoreBackup(backup);

        Assert.False(summary.CredentialsChanged,
            "No credentials change should be reported when the backup key equals the stored key.");
        Assert.Equal(key, _secretProtector.Unprotect(liveConfig.SeerrApiKey));
    }

    [Fact]
    public void RestoreConfiguration_SeerrCleanupAgeDays_WhenNull_LeavesExistingValue()
    {
        // When the backup carries null (field absent - e.g. older plugin version that did not
        // export this field), the live config value must be left completely unchanged.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrCleanupAgeDays = 77;
        var backup = MakeMinimalValidBackup();
        backup.SeerrCleanupAgeDays = null;

        service.RestoreBackup(backup);

        Assert.Equal(77, liveConfig.SeerrCleanupAgeDays);
    }

    [Fact]
    public void RestoreConfiguration_SeerrUrl_HttpsScheme_IsApplied()
    {
        // A valid https:// URL must be applied normally.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrUrl = "https://old.seerr.example.com";
        var backup = MakeMinimalValidBackup();
        backup.SeerrUrl = "https://new.seerr.example.com";

        service.RestoreBackup(backup);

        Assert.Equal("https://new.seerr.example.com", liveConfig.SeerrUrl);
    }

    [Fact]
    public void RestoreBackup_FileWriteFails_ConfigStillRestored()
    {
        // Data files are written first, THEN config is updated. If file I/O fails (no timeline/baseline in this backup), RestoreConfiguration must still run - the config restore is independent of data-file success.
        var (service, liveConfig, configMock) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        // No timeline/baseline -> no file writes occur; config restore must still run.
        backup.GrowthTimeline = null;
        backup.GrowthBaseline = null;
        backup.Language = "de";

        var summary = service.RestoreBackup(backup);

        // File writes were skipped (nothing to restore).
        Assert.False(summary.TimelineRestored);
        Assert.False(summary.BaselineRestored);

        // Config restore ran independently.
        Assert.True(summary.ConfigurationRestored);
        Assert.Equal("de", liveConfig.Language);
        configMock.Verify(c => c.ReadAndMutate(It.IsAny<Action<PluginConfiguration>>()), Times.Once);
    }

    [Fact]
    public void CreateBackup_ExcludeSecrets_RedactsArrInstanceApiKeys()
    {
        // Default export (includeSecrets:false) must strip every Arr API key so the file can be shared without leaking plaintext credentials, while leaving the Name/Url intact so a restore can still preserve the live key by name.
        var liveConfig = new PluginConfiguration();
        liveConfig.RadarrInstances.Add(new ArrInstanceConfig
        { Name = "R1", Url = "http://r:7878", ApiKey = "radarr-secret" });
        liveConfig.SonarrInstances.Add(new ArrInstanceConfig
        { Name = "S1", Url = "http://s:8989", ApiKey = "sonarr-secret" });

        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object,
            growthTimeline: null,
            secretProtector: _secretProtector);

        var backup = service.CreateBackup();

        Assert.All(backup.RadarrInstances, i => Assert.Equal(string.Empty, i.ApiKey));
        Assert.All(backup.SonarrInstances, i => Assert.Equal(string.Empty, i.ApiKey));
        Assert.False(backup.ContainsSecrets);
        // Non-key fields survive the redaction.
        Assert.Equal("R1", backup.RadarrInstances[0].Name);
        Assert.Equal("http://r:7878", backup.RadarrInstances[0].Url);
        Assert.Equal("S1", backup.SonarrInstances[0].Name);
        Assert.Equal("http://s:8989", backup.SonarrInstances[0].Url);
    }

    [Fact]
    [Trait("Category", "Security")]
    public void RestoreBackup_SeerrSkipCertTrue_AppliedWithWarning()
    {
        var pluginLogMock = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService>();
        var liveConfig = new PluginConfiguration();
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        TestMockFactory.SetupReadAndMutate(configMock, liveConfig);

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            pluginLogMock.Object,
            TestMockFactory.CreateLogger<BackupService>().Object);

        liveConfig.SeerrSkipCertificateValidation = false;
        var backup = MakeMinimalValidBackup();
        backup.SeerrSkipCertificateValidation = true;

        service.RestoreBackup(backup);

        Assert.True(liveConfig.SeerrSkipCertificateValidation);
        pluginLogMock.Verify(
            p => p.LogWarning(
                "Backup",
                It.Is<string>(msg => msg.Contains("enabling TLS certificate validation bypass", StringComparison.Ordinal)
                                     && msg.Contains("Seerr", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Microsoft.Extensions.Logging.ILogger?>()),
            Times.AtLeastOnce);
    }

    [Fact]
    [Trait("Category", "Security")]
    public void RestoreBackup_SeerrSkipCertAbsent_KeepsLiveValue()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SeerrSkipCertificateValidation = true;
        var backup = MakeMinimalValidBackup();
        backup.SeerrSkipCertificateValidation = null;

        service.RestoreBackup(backup);

        Assert.True(liveConfig.SeerrSkipCertificateValidation);
    }

    [Fact]
    [Trait("Category", "Security")]
    public void RestoreBackup_ArrSkipCertAbsent_KeepsLiveValue()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.RadarrInstances.Add(new ArrInstanceConfig { Name = "R1", Url = "https://r:7878", ApiKey = "live-key", SkipCertificateValidation = true });
        var backup = MakeMinimalValidBackup();
        backup.RadarrInstances.Add(new BackupArrInstance { Name = "R1", Url = "https://r:7878", ApiKey = string.Empty, SkipCertificateValidation = null });

        service.RestoreBackup(backup);

        Assert.True(liveConfig.RadarrInstances[0].SkipCertificateValidation);
    }

    [Theory]
    [Trait("Category", "Security")]
    [InlineData("trash\0evil")]
    [InlineData("trash\nnewline")]
    [InlineData("trash\twith-tab")]
    [InlineData("../../escape")]
    public void RestoreBackup_UnsafeTrashPath_DefangedToDefault(string trashPath)
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.TrashFolderPath = trashPath;

        service.RestoreBackup(backup);

        Assert.Equal(".jellyfin-trash", liveConfig.TrashFolderPath);
    }

    [Fact]
    public void RestoreBackup_TraktSourcingEnabled_RestoredVerbatim()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        var backup = MakeMinimalValidBackup();
        backup.DiscoveryUserAccessEnabled = true;
        backup.TraktSourcingEnabled = true;

        service.RestoreBackup(backup);

        Assert.True(liveConfig.DiscoveryUserAccessEnabled);
        Assert.True(liveConfig.TraktSourcingEnabled);
    }

    [Fact]
    public void RestoreBackup_TraktSourcingEnabled_DiscoveryDisabled_PreservedVerbatim()
    {
        // No Discovery gate on import. Enforcement happens at the use sites, so a stored
        // true survives a Discovery off/on cycle.
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.TraktSourcingEnabled = false;
        var backup = MakeMinimalValidBackup();
        backup.DiscoveryUserAccessEnabled = false;
        backup.TraktSourcingEnabled = true;

        service.RestoreBackup(backup);

        Assert.False(liveConfig.DiscoveryUserAccessEnabled);
        Assert.True(liveConfig.TraktSourcingEnabled);
    }

    [Fact]
    public void RestoreBackup_TraktSourcingEnabledFalse_OverwritesLiveTrue()
    {
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.TraktSourcingEnabled = true;
        var backup = MakeMinimalValidBackup();
        backup.TraktSourcingEnabled = false;

        service.RestoreBackup(backup);

        Assert.True(liveConfig.DiscoveryUserAccessEnabled);
        Assert.False(liveConfig.TraktSourcingEnabled);
    }

    [Fact]
    public void CreateBackup_TraktSourcingEnabled_ExportedOneToOne()
    {
        // Export is always verbatim, so the round-trip stays lossless with Discovery disabled.
        var liveConfig = new PluginConfiguration
        {
            DiscoveryUserAccessEnabled = false,
            TraktSourcingEnabled = true
        };
        var configMock = new Mock<IPluginConfigurationService>();
        configMock.Setup(c => c.GetConfiguration()).Returns(liveConfig);
        configMock.Setup(c => c.IsInitialized).Returns(true);
        configMock.Setup(c => c.PluginVersion).Returns("1.0.0");

        var service = new BackupService(
            _tempDir,
            configMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object,
            growthTimeline: null,
            secretProtector: _secretProtector);

        var backup = service.CreateBackup();

        Assert.False(backup.DiscoveryUserAccessEnabled);
        Assert.True(backup.TraktSourcingEnabled);
    }

    [Fact]
    public void RestoreBackup_LegacyBackupWithoutTraktField_DisablesSourcing()
    {
        // Backups predating the Trakt flag default to false, matching the live default.
        var json = "{ \"backupVersion\": 1, \"createdAt\": \"2026-10-14T13:19:44Z\","
            + " \"pluginVersion\": \"3.1.0.0\", \"language\": \"de\", \"discoveryUserAccessEnabled\": true }";
        var backup = BackupService.DeserializeBackup(json);
        Assert.NotNull(backup);
        Assert.False(backup.TraktSourcingEnabled);

        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.TraktSourcingEnabled = true;

        service.RestoreBackup(backup);

        Assert.True(liveConfig.DiscoveryUserAccessEnabled);
        Assert.False(liveConfig.TraktSourcingEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Backup_SimklSourcingEnabled_SurvivesFullExportRestoreCycleWithoutHistoryOrTokens(bool enabled)
    {
        var sourceConfig = new PluginConfiguration { SimklSourcingEnabled = enabled };
        var sourceMock = new Mock<IPluginConfigurationService>();
        sourceMock.Setup(c => c.GetConfiguration()).Returns(sourceConfig);
        sourceMock.Setup(c => c.IsInitialized).Returns(true);
        sourceMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        var historyFolder = Directory.CreateDirectory(Path.Join(_tempDir, "simkl-history-v1"));
        File.WriteAllText(
            Path.Join(historyFolder.FullName, Guid.NewGuid().ToString("N") + ".json"),
            "{\"tokenFingerprint\":\"history-marker\",\"token\":\"simkl_at_secret\"}");
        var exporter = new BackupService(
            _tempDir,
            sourceMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object,
            growthTimeline: null,
            secretProtector: _secretProtector);

        var json = BackupService.SerializeBackup(exporter.CreateBackup(includeSecrets: true));
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SimklSourcingEnabled = !enabled;
        service.RestoreBackup(BackupService.DeserializeBackup(json)!);

        Assert.Equal(enabled, liveConfig.SimklSourcingEnabled);
        Assert.DoesNotContain("history-marker", json, StringComparison.Ordinal);
        Assert.DoesNotContain("simkl_at_", json, StringComparison.Ordinal);
    }

    [Fact]
    public void RestoreBackup_LegacyBackupWithoutSimklField_DisablesSourcing()
    {
        var json = "{ \"backupVersion\": 1, \"createdAt\": \"2026-10-14T13:19:44Z\","
            + " \"pluginVersion\": \"3.1.0.0\", \"language\": \"de\", \"discoveryUserAccessEnabled\": true }";
        var backup = BackupService.DeserializeBackup(json);
        Assert.NotNull(backup);
        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        liveConfig.SimklSourcingEnabled = true;

        service.RestoreBackup(backup);

        Assert.False(liveConfig.SimklSourcingEnabled);
    }

    [Fact]
    public void BackupData_CoversAllUserFacingConfigurationProperties()
    {
        // Guards against silently dropping a newly added setting from backup and restore.
        // Every PluginConfiguration property must either round-trip through BackupData or
        // be listed below with its reason.
        var excluded = new HashSet<string>(StringComparer.Ordinal)
        {
            // Migration marker, not a setting.
            nameof(PluginConfiguration.ConfigVersion),
            // No UI surface, always default. Restore never touches it.
            nameof(PluginConfiguration.TraktTimeoutSeconds),
            // Safe built-in defaults, intentionally not backed up.
            nameof(PluginConfiguration.MaxRecommendationsPerUser),
            nameof(PluginConfiguration.EnsembleAlphaMin),
            nameof(PluginConfiguration.EnsembleAlphaMax),
            nameof(PluginConfiguration.EnsembleGenrePenaltyFloor),
            // Runtime statistics, rebuilt by scheduled runs.
            nameof(PluginConfiguration.TotalBytesFreed),
            nameof(PluginConfiguration.TotalItemsDeleted),
            nameof(PluginConfiguration.LastCleanupTimestamp),
        };

        var covered = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(PluginConfiguration.ExcludedLibraries),
            nameof(PluginConfiguration.OrphanMinAgeDays),
            nameof(PluginConfiguration.PluginLogLevel),
            nameof(PluginConfiguration.TrickplayTaskMode),
            nameof(PluginConfiguration.EmptyMediaFolderTaskMode),
            nameof(PluginConfiguration.OrphanedSubtitleTaskMode),
            nameof(PluginConfiguration.LinkRepairTaskMode),
            nameof(PluginConfiguration.SeerrCleanupTaskMode),
            nameof(PluginConfiguration.SeerrCleanupAgeDays),
            nameof(PluginConfiguration.SeerrUrl),
            nameof(PluginConfiguration.SeerrApiKey),
            nameof(PluginConfiguration.SeerrSkipCertificateValidation),
            nameof(PluginConfiguration.DiscoveryUserAccessEnabled),
            nameof(PluginConfiguration.TraktSourcingEnabled),
            nameof(PluginConfiguration.SimklSourcingEnabled),
            nameof(PluginConfiguration.UseTrash),
            nameof(PluginConfiguration.TrashFolderPath),
            nameof(PluginConfiguration.TrashRetentionDays),
            nameof(PluginConfiguration.RadarrInstances),
            nameof(PluginConfiguration.SonarrInstances),
            nameof(PluginConfiguration.CodecCardOrder),
            nameof(PluginConfiguration.Language),
            nameof(PluginConfiguration.RecommendationsTaskMode),
            nameof(PluginConfiguration.SyncRecommendationsToPlaylist),
        };

        var actual = typeof(PluginConfiguration)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(p => p.Name)
            .ToList();

        // No property may exist outside both sets, otherwise it silently skips backup.
        Assert.DoesNotContain(actual, n => !covered.Contains(n) && !excluded.Contains(n));
        // Every claimed cover must name a real property, otherwise the guard rots.
        Assert.DoesNotContain(covered, n => !actual.Contains(n));

        // Every covered property must have a matching BackupData field, compared by the
        // camelCase JSON contract both sides share.
        var backupJsonNames = typeof(BackupData)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(covered, n => !backupJsonNames.Contains(ToCamelCase(n)));
    }

    private static string ToCamelCase(string name) =>
        string.IsNullOrEmpty(name) ? name : char.ToLowerInvariant(name[0]) + name[1..];

    [Fact]
    public void Backup_TraktSourcingEnabled_SurvivesFullExportRestoreCycle()
    {
        var sourceConfig = new PluginConfiguration
        {
            DiscoveryUserAccessEnabled = false,
            TraktSourcingEnabled = true
        };
        var sourceMock = new Mock<IPluginConfigurationService>();
        sourceMock.Setup(c => c.GetConfiguration()).Returns(sourceConfig);
        sourceMock.Setup(c => c.IsInitialized).Returns(true);
        sourceMock.Setup(c => c.PluginVersion).Returns("1.0.0");
        var exporter = new BackupService(
            _tempDir,
            sourceMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<BackupService>().Object,
            growthTimeline: null,
            secretProtector: _secretProtector);

        var backup = exporter.CreateBackup(includeSecrets: true);
        var roundTripped = BackupService.DeserializeBackup(BackupService.SerializeBackup(backup));
        Assert.NotNull(roundTripped);

        var (service, liveConfig, _) = CreateServiceWithInitializedConfig();
        service.RestoreBackup(roundTripped);

        Assert.False(liveConfig.DiscoveryUserAccessEnabled);
        Assert.True(liveConfig.TraktSourcingEnabled);
    }
}
