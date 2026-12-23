using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl.External;

/// <summary>
///     Verifies <see cref="OfficialSimklPluginReader"/>: it classifies the login the official SIMKL plugin stored,
///     reports an inconclusive read as unknown, never writes the file and never prints the token.
/// </summary>
[Collection("ConfigOverride")]
public sealed class OfficialSimklPluginReaderTests : IDisposable
{
    private const string Token = "simkl_at_abc";
    private const string FarFuture = "2099-01-01T00:00:00Z";

    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Owner = new("11111111-1111-1111-1111-111111111111");

    private readonly string _dir;
    private readonly string _configPath;

    public OfficialSimklPluginReaderTests()
    {
        _dir = Path.Join(Path.GetTempPath(), "jfh-simkl-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _configPath = Path.Join(_dir, OfficialSimklPluginReader.ConfigFileName);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    private static OfficialSimklPluginReader Create(string? configPath, Func<bool>? isPresent = null)
        => new(
            isPresent ?? (() => true),
            configPath,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<OfficialSimklPluginReader>().Object);

    private static string Config(string token = Token, string expiry = FarFuture) =>
        $"""
         <PluginConfiguration><UserConfigs><UserConfig>
           <Id>{Owner}</Id>
           <UserToken>{token}</UserToken><RefreshToken>r</RefreshToken>
           <TokenExpiresAt>{expiry}</TokenExpiresAt>
         </UserConfig></UserConfigs></PluginConfiguration>
         """;

    private SimklLogin Read(string xml, Guid? userId = null, DateTimeOffset? now = null)
    {
        File.WriteAllText(_configPath, xml);
        var login = Create(_configPath).Read(userId ?? Owner, now ?? Now);
        Assert.Equal(xml, File.ReadAllText(_configPath));
        return login;
    }

    private static void AssertState(SimklLoginState expected, SimklLogin login)
        => Assert.Equal(new SimklLogin(expected, null), login);

    [Fact]
    public void Constants_MatchTheOfficialPlugin()
    {
        Assert.Equal("868dc2dcf0ce6e5a2feca8c0b2f3fbfa92ea30d20ec7983036cb053196b2e136", OfficialSimklPluginReader.ClientId);
        Assert.Equal(new Guid("07CAEF58-A94B-4211-A62C-F9774E04EBDB"), OfficialSimklPluginReader.PluginId);
        Assert.Equal("Jellyfin.Plugin.Simkl.xml", OfficialSimklPluginReader.ConfigFileName);
    }

    [Fact]
    public void Read_CurrentLogin_IsUsable()
        => Assert.Equal(new SimklLogin(SimklLoginState.Usable, Token), Read(Config()));

    [Fact]
    public void Read_PluginSettingsAroundTheLogin_AreIgnored()
    {
        var xml = Config()
            .Replace("<UserConfigs>", "<Extra><Nested>1</Nested></Extra><UserConfigs>", StringComparison.Ordinal)
            .Replace("<RefreshToken>", "<ScrobbleMovies>true</ScrobbleMovies><Excluded><string>a</string></Excluded><RefreshToken>", StringComparison.Ordinal);

        Assert.Equal(SimklLoginState.Usable, Read(xml).State);
    }

    [Theory]
    [InlineData("<PluginConfiguration xmlns='urn:simkl'>", "</PluginConfiguration>")]
    [InlineData("<?xml version=\"1.0\"?><PluginConfiguration xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance'>", "</PluginConfiguration>")]
    public void Read_NamespacedDocument_IsUsable(string open, string close)
    {
        var xml = Config()
            .Replace("<PluginConfiguration>", open, StringComparison.Ordinal)
            .Replace("</PluginConfiguration>", close, StringComparison.Ordinal);

        Assert.Equal(new SimklLogin(SimklLoginState.Usable, Token), Read(xml));
    }

    [Fact]
    public void Read_SecondUser_IsFound()
    {
        var other = $"<UserConfig><Id>{Guid.NewGuid()}</Id><UserToken>legacy</UserToken></UserConfig>";
        var xml = Config().Replace("<UserConfigs>", "<UserConfigs>" + other, StringComparison.Ordinal);

        Assert.Equal(new SimklLogin(SimklLoginState.Usable, Token), Read(xml));
    }

    [Theory]
    [InlineData("2020-01-01T00:00:00Z")]
    [InlineData("2026-06-01T12:00:00Z")]
    [InlineData("")]
    [InlineData("not-a-date")]
    public void Read_PastExpiry_IsExpired(string expiry)
        => AssertState(SimklLoginState.Expired, Read(Config(expiry: expiry)));

    [Fact]
    public void Read_NoExpiryElement_IsUnknown()
        => AssertState(
            SimklLoginState.Unknown,
            Read(Config().Replace($"<TokenExpiresAt>{FarFuture}</TokenExpiresAt>", string.Empty, StringComparison.Ordinal)));

    [Fact]
    public void Read_OldToken_IsOutdated()
        => AssertState(SimklLoginState.Outdated, Read(Config(token: "legacy123")));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Read_BlankToken_IsMissing(string token)
        => AssertState(SimklLoginState.Missing, Read(Config(token: token)));

    // Sign-out writes UserToken as an empty element, so only that shape (or no row) means signed out.
    [Theory]
    [InlineData("<PluginConfiguration><UserConfigs/></PluginConfiguration>")]
    [InlineData("<PluginConfiguration><UserConfigs><UserConfig><Id>11111111-1111-1111-1111-111111111111</Id><UserToken /></UserConfig></UserConfigs></PluginConfiguration>")]
    public void Read_NoStoredToken_IsMissing(string xml)
        => AssertState(SimklLoginState.Missing, Read(xml));

    public static TheoryData<string> ChangedRows => new()
    {
        Config().Replace("Id>", "UserId>", StringComparison.Ordinal),
        Config().Replace($"<Id>{Owner}</Id>", string.Empty, StringComparison.Ordinal),
        Config().Replace(Owner.ToString(), "not-a-guid", StringComparison.Ordinal),
        Config().Replace("<UserConfigs>", "<UserConfigs><UserConfig><UserToken/></UserConfig>", StringComparison.Ordinal),
        Config().Replace("</UserConfigs>", "<UserConfig><UserToken/></UserConfig></UserConfigs>", StringComparison.Ordinal),
        Config().Replace("UserToken>", "AccessToken>", StringComparison.Ordinal),
        Config().Replace($"<UserToken>{Token}</UserToken>", string.Empty, StringComparison.Ordinal),
    };

    [Theory]
    [MemberData(nameof(ChangedRows), DisableDiscoveryEnumeration = true)]
    public void Read_ChangedRowLayout_IsUnknown(string xml)
        => AssertState(SimklLoginState.Unknown, Read(xml));

    [Fact]
    public void Read_OtherUser_IsMissing()
        => AssertState(SimklLoginState.Missing, Read(Config(), userId: Guid.NewGuid()));

    [Fact]
    public void Read_NoFile_IsMissing()
        => AssertState(SimklLoginState.Missing, Create(_configPath).Read(Owner, Now));

    [Fact]
    public void Read_NoConfigLocation_IsUnknown()
    {
        AssertState(SimklLoginState.Unknown, Create(null).Read(Owner, Now));
        AssertState(SimklLoginState.Unknown, Create(Path.Join(_dir, "absent", "x.xml")).Read(Owner, Now));
    }

    [Fact]
    public void Read_UnopenableFile_IsUnknown()
        => AssertState(SimklLoginState.Unknown, Create(_dir).Read(Owner, Now));

    [Fact]
    public void Read_EmptyUserId_IsUnknown()
        => AssertState(SimklLoginState.Unknown, Read(Config(), userId: Guid.Empty));

    public static TheoryData<string> BrokenFiles => new()
    {
        string.Empty,
        Config()[..80],
        "<!DOCTYPE PluginConfiguration>" + Config(),
        "<PluginConfiguration/>",
        "<PluginConfiguration><Other/></PluginConfiguration>",
        "<Other><UserConfigs/></Other>",
        "<PluginConfiguration><Other><UserConfigs/></Other></PluginConfiguration>",
        "<PluginConfiguration><UserConfigs/><UserConfigs/></PluginConfiguration>",
        "<PluginConfiguration><UserConfigs xmlns='urn:changed'/></PluginConfiguration>",
        "<PluginConfiguration><UserConfigs><Account/></UserConfigs></PluginConfiguration>",
        Config().Replace("<PluginConfiguration>", "<PluginConfiguration><!--" + new string('x', 4 * 1024 * 1024) + "-->", StringComparison.Ordinal),
    };

    [Theory]
    [MemberData(nameof(BrokenFiles), DisableDiscoveryEnumeration = true)]
    public void Read_BrokenFile_IsUnknown(string xml)
        => AssertState(SimklLoginState.Unknown, Read(xml));

    [Theory]
    [InlineData("2026-06-01T13:00:00Z", SimklLoginState.Usable)]
    [InlineData("2026-06-01T11:00:00Z", SimklLoginState.Expired)]
    [InlineData("2026-06-01T14:30:00+02:00", SimklLoginState.Usable)]
    [InlineData("2026-06-01T13:30:00+02:00", SimklLoginState.Expired)]
    [InlineData("2026-06-01T12:30:00", SimklLoginState.Usable)]
    [InlineData("2026-06-01T11:30:00", SimklLoginState.Expired)]
    [InlineData("2026-06-01T12:00:00.0000001", SimklLoginState.Usable)]
    public void Read_LocalAndUtcExpiry_AreCompared_AsInstants(string expiry, SimklLoginState expected)
        => Assert.Equal(expected, Read(Config(expiry: expiry), now: Now.ToOffset(TimeSpan.FromHours(5))).State);

    [Fact]
    public void IsPresent_ReflectsTheProbe()
    {
        Assert.True(Create(_configPath, () => true).IsPresent());
        Assert.False(Create(_configPath, () => false).IsPresent());
    }

    [Fact]
    public void IsPresent_ProbeThrows_ReturnsFalse()
        => Assert.False(Create(_configPath, () => throw new InvalidOperationException("boom")).IsPresent());

    [Fact]
    public void ToString_NeverContainsToken()
    {
        var text = Read(Config()).ToString();

        Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
        Assert.Contains(nameof(SimklLoginState.Usable), text, StringComparison.Ordinal);
    }
}
