using System.Globalization;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Trakt.External;

/// <summary>
///     Verifies <see cref="OfficialTraktPluginReader"/>: presence probing never throws, and token reads of the
///     official Trakt plugin's config file are strictly read-only, match on the Jellyfin user id, skip expired or
///     unusable tokens, and fail closed on a missing, malformed, locked, or hostile config.
/// </summary>
[Collection("ConfigOverride")]
public sealed class OfficialTraktPluginReaderTests : IDisposable
{
    private readonly string _dir;
    private readonly string _configPath;

    public OfficialTraktPluginReaderTests()
    {
        _dir = Path.Join(Path.GetTempPath(), "opencode", "review125-trakt-ext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _configPath = Path.Join(_dir, OfficialTraktPluginGuids.ConfigFileName);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }

        GC.SuppressFinalize(this);
    }

    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid InventoryOwner = new("11111111-2222-3333-4444-555555555555");

    private static OfficialTraktPluginReader Create(Func<bool> isPresent, string? configPath)
        => new(
            isPresent,
            configPath,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<OfficialTraktPluginReader>().Object);

    private void WriteConfig(string xml) => File.WriteAllText(_configPath, xml);

    private static string OneUser(Guid userId, string access, string refresh, string expiration) =>
        $"""
         <?xml version="1.0"?>
         <PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
           <TraktUsers>
             <TraktUser>
               <AccessToken>{access}</AccessToken>
               <RefreshToken>{refresh}</RefreshToken>
               <LinkedMbUserId>{userId}</LinkedMbUserId>
               <AccessTokenExpiration>{expiration}</AccessTokenExpiration>
             </TraktUser>
           </TraktUsers>
         </PluginConfiguration>
         """;

    private static string Iso(DateTimeOffset value) => value.ToString("o", CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("linked", true)]
    [InlineData("empty", false)]
    [InlineData("expired", false)]
    [InlineData("malformed", null)]
    [InlineData("missing", null)]
    public void PersonalSourceLinkStatusMapsRealReaderCompleteAndUnreadableInventories(string state, bool? expected)
    {
        if (state != "missing")
        {
            WriteConfig(state switch
            {
                "linked" => OneUser(InventoryOwner, "synthetic", "unused", Iso(Now.AddHours(1))),
                "expired" => OneUser(InventoryOwner, "synthetic", "unused", Iso(Now.AddHours(-1))),
                "empty" => "<PluginConfiguration><TraktUsers/></PluginConfiguration>",
                _ => "<PluginConfiguration>",
            });
        }

        var service = new TraktPersonalSourceService(Create(() => true, _configPath), () => Now);
        Assert.Equal(expected, service.GetLinkStatus(InventoryOwner, new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { TraktSourcingEnabled = true }));
    }

    public static TheoryData<string, bool> InventoryLayouts => new()
    {
        { "<PluginConfiguration><TraktUsers><LinkedAccount/></TraktUsers></PluginConfiguration>", false },
        { "<PluginConfiguration><TraktUsers><TraktUser/><LinkedAccount/></TraktUsers></PluginConfiguration>", false },
        { "<PluginConfiguration><Other><TraktUsers/></Other></PluginConfiguration>", false },
        { "<Other><TraktUsers/></Other>", false },
        { "<TraktUsers/>", false },
        { "<PluginConfiguration><TraktUsers xmlns='urn:changed'/></PluginConfiguration>", false },
        { "<PluginConfiguration><TraktUsers><x:TraktUser xmlns:x='urn:changed'/></TraktUsers></PluginConfiguration>", false },
        { "<PluginConfiguration><TraktUsers/><TraktUsers/></PluginConfiguration>", false },
        { "<PluginConfiguration><TraktUsers/><TraktUser/></PluginConfiguration>", false },
        { "<PluginConfiguration><TraktUsers><Wrapper><TraktUser/></Wrapper></TraktUsers></PluginConfiguration>", false },
        { "<PluginConfiguration><TraktUsers/></PluginConfiguration>", true },
        { "<PluginConfiguration><TraktUsers> <!-- empty --> </TraktUsers></PluginConfiguration>", true },
        { "<PluginConfiguration><TraktUsers><TraktUser/></TraktUsers></PluginConfiguration>", true },
        { "<PluginConfiguration xmlns='urn:official'><TraktUsers/></PluginConfiguration>", true },
        { CredentialLayout("AccessToken", nested: true), false },
        { CredentialLayout("LinkedMbUserId", nested: true), false },
        { CredentialLayout("AccessTokenExpiration", nested: true), false },
        { "<PluginConfiguration><TraktUsers><TraktUser><Credentials><AccessToken>synthetic</AccessToken><LinkedMbUserId>" + InventoryOwner + "</LinkedMbUserId><AccessTokenExpiration>" + Iso(Now.AddHours(1)) + "</AccessTokenExpiration></Credentials></TraktUser></TraktUsers></PluginConfiguration>", false },
        { CredentialLayout("AccessToken", nested: false), false },
        { CredentialLayout("LinkedMbUserId", nested: false), false },
        { CredentialLayout("AccessTokenExpiration", nested: false), false },
        { CredentialLayout("AccessToken", nested: false, validPrefix: true), false },
        { CredentialLayout("LinkedMbUserId", nested: false, validPrefix: true), false },
        { CredentialLayout("AccessTokenExpiration", nested: false, validPrefix: true), false },
        { OneUser(InventoryOwner, string.Empty, "unused", Iso(Now.AddHours(1))), true },
        { OneUser(InventoryOwner, "   ", "unused", Iso(Now.AddHours(1))), true },
        { OneUser(InventoryOwner, "synthetic", "unused", Iso(Now.AddHours(-1))), true },
        { OneUser(InventoryOwner, "synthetic", "unused", string.Empty), true },
        { OneUser(InventoryOwner, "synthetic", "unused", Iso(Now.AddHours(1))).Replace("AccessTokenExpiration", "ExpiresAt", StringComparison.Ordinal), false },
        { OneUser(InventoryOwner, "synthetic", "unused", Iso(Now.AddHours(1))).Replace($"<AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration>", string.Empty, StringComparison.Ordinal), false },
        { OneUser(InventoryOwner, string.Empty, "unused", Iso(Now.AddHours(1))).Replace("AccessTokenExpiration", "ExpiresAt", StringComparison.Ordinal), true },
        { OneUser(InventoryOwner, "synthetic", "unused", Iso(Now.AddHours(1))).Replace(InventoryOwner.ToString(), string.Empty, StringComparison.Ordinal), true },
    };

    private static string CredentialLayout(string fieldName, bool nested, bool validPrefix = false)
    {
        var value = fieldName switch
        {
            "AccessToken" => "synthetic",
            "LinkedMbUserId" => InventoryOwner.ToString(),
            _ => Iso(Now.AddHours(1)),
        };
        var field = $"<{fieldName}>{value}</{fieldName}>";
        var body = $"<AccessToken>synthetic</AccessToken><LinkedMbUserId>{InventoryOwner}</LinkedMbUserId><AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration>";
        var changedField = nested
            ? $"<Credentials>{field}</Credentials>"
            : $"<{fieldName} xmlns='urn:changed'>{value}</{fieldName}>";
        var prefix = validPrefix ? $"<TraktUser>{body}</TraktUser>" : string.Empty;
        return $"<PluginConfiguration><TraktUsers>{prefix}<TraktUser>{body.Replace(field, changedField, StringComparison.Ordinal)}</TraktUser></TraktUsers></PluginConfiguration>";
    }

    [Theory]
    [MemberData(nameof(InventoryLayouts))]
    public void OnlyTheOfficialImmediateRowLayoutIsAConclusiveInventory(string xml, bool conclusive)
    {
        WriteConfig(xml);
        var reader = Create(() => true, _configPath);
        Assert.Equal(conclusive, reader.TryReadToken(InventoryOwner, Now, out var token));
        Assert.Null(token);
        Assert.Empty(reader.GetLinkedUserIds(Now));
        Assert.Equal(xml, File.ReadAllText(_configPath));
    }

    [Theory]
    [MemberData(nameof(InventoryLayouts))]
    public async Task RealInventoryLayoutPreservesCachesAndCooldownUnlessUnlinkIsConclusive(string xml, bool conclusive)
    {
        ControllerTestFactory.InitializePluginInstance();
        try
        {
            Plugin.Instance!.Configuration.TraktSourcingEnabled = true;
            var owner = InventoryOwner;
            await File.WriteAllTextAsync(_configPath, OneUser(owner, "synthetic", "unused", Iso(Now.AddHours(1))), TestContext.Current.CancellationToken);
            var reader = Create(() => true, _configPath);
            var sources = new TraktPersonalSourceService(reader, () => Now);
            var source = Assert.IsType<TraktPersonalSource>(await sources.ResolveAsync(owner, Plugin.Instance.Configuration, TestContext.Current.CancellationToken));
            var cacheNow = Now.UtcDateTime;
            var cache = new TraktCacheService(() => cacheNow);
            var prediction = new DiscoveryResult { UserId = owner, GeneratedAt = Now.UtcDateTime };
            var binding = TraktDiscoveryService.CurrentSourceBinding(source);
            var lease = cache.SetPersonalWithLease(owner, prediction, binding);
            cache.MarkPersonalFailed(owner, TimeSpan.FromMinutes(5), binding);
            var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
            var scoring = new Mock<ISeerrDiscoveryService>(MockBehavior.Strict);
            var service = new TraktDiscoveryService(factory.Object, sources, scoring.Object, cache,
                TestMockFactory.CreatePluginLogService(), Mock.Of<IUserManager>(), TestMockFactory.CreateLogger<TraktDiscoveryService>().Object);
            await File.WriteAllTextAsync(_configPath, xml, TestContext.Current.CancellationToken);

            Assert.Equal(conclusive, sources.IsConfirmedUnlinked(owner, Plugin.Instance.Configuration));
            Assert.Null(await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(!conclusive, cache.IsPersonalBackoffActive(owner));
            if (conclusive)
            {
                Assert.Null(cache.GetPersonal(owner, TimeSpan.FromHours(12)));
            }
            else
            {
                Assert.Same(prediction, cache.GetPersonal(owner, TimeSpan.FromHours(12)));
                var preserved = cache.GetPredictionLease(owner, true, TimeSpan.FromHours(12))!;
                Assert.Equal(lease.EntryId, preserved.EntryId);
                Assert.Equal(binding, preserved.ProducerIdentity);
                cacheNow = cacheNow.AddMinutes(5).AddTicks(-1);
                Assert.True(cache.IsPersonalBackoffActive(owner));
                cacheNow = cacheNow.AddTicks(1);
                Assert.False(cache.IsPersonalBackoffActive(owner));
            }

            Assert.Equal(xml, await File.ReadAllTextAsync(_configPath, TestContext.Current.CancellationToken));
            factory.VerifyNoOtherCalls();
            scoring.VerifyNoOtherCalls();
        }
        finally
        {
            ControllerTestFactory.TeardownPluginInstance();
        }
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("missing-token")]
    [InlineData("different-user")]
    public void RecognizedUnusableRowsConcludeAnUnlink(string boundary)
    {
        var owner = Guid.NewGuid();
        WriteConfig(OneUser(boundary == "different-user" ? Guid.NewGuid() : owner,
            boundary == "missing-token" ? string.Empty : "synthetic", "unused",
            Iso(boundary == "expired" ? Now.AddHours(-1) : Now.AddHours(1))));
        Assert.True(Create(() => true, _configPath).TryReadToken(owner, Now, out var token));
        Assert.Null(token);
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("malformed")]
    [InlineData("foreign-schema")]
    public void InconclusiveTokenReadIsNotAConfirmedUnlink(string boundary)
    {
        var user = Guid.NewGuid();
        string xml;
        if (boundary == "malformed")
        {
            xml = "<broken";
        }
        else if (boundary == "foreign-schema")
        {
            xml = "<ChangedConfiguration />";
        }
        else
        {
            xml = OneUser(user, "synthetic", "unused", Iso(Now.AddHours(1)));
        }

        WriteConfig(xml);
        using var locked = boundary == "locked" ? new FileStream(_configPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        var reader = Create(() => true, _configPath);
        Assert.False(reader.TryReadToken(user, Now, out var token));
        Assert.Null(token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompleteTokenReadDistinguishesLinkedAndConfirmedUnlinked(bool linked)
    {
        var user = Guid.NewGuid();
        WriteConfig(linked ? OneUser(user, "synthetic", "unused", Iso(Now.AddHours(1))) : "<PluginConfiguration><TraktUsers /></PluginConfiguration>");
        Assert.True(Create(() => true, _configPath).TryReadToken(user, Now, out var token));
        Assert.Equal(linked, token is not null);
    }

    [Fact]
    public void IsPresent_DelegateTrue_ReturnsTrue()
    {
        var reader = Create(() => true, _configPath);
        Assert.True(reader.IsPresent());
    }

    [Fact]
    public void IsPresent_DelegateThrows_TreatedAsAbsent()
    {
        // A presence probe must never leak an exception into discovery/UI.
        var reader = Create(() => throw new InvalidOperationException("boom"), _configPath);
        Assert.False(reader.IsPresent());
    }

    [Fact]
    public void TryGetToken_LinkedUserWithLiveToken_ReturnsToken()
    {
        var userId = Guid.NewGuid();
        WriteConfig(OneUser(userId, "acc-123", "ref-123", Iso(Now.AddHours(2))));

        var reader = Create(() => true, _configPath);
        var token = reader.TryGetToken(userId, Now);

        Assert.NotNull(token);
        Assert.Equal("acc-123", token!.AccessToken);
        Assert.True(token.AccessTokenExpiration > Now);
    }

    [Fact]
    public void TryGetToken_ExpiredToken_SkippedReturnsNull()
    {
        // Expired tokens are left for the official plugin to rotate; the reader never refreshes.
        var userId = Guid.NewGuid();
        WriteConfig(OneUser(userId, "acc", "ref", Iso(Now.AddMinutes(-1))));

        var reader = Create(() => true, _configPath);
        Assert.Null(reader.TryGetToken(userId, Now));
    }

    [Fact]
    public void TryGetToken_UserNotLinked_ReturnsNull()
    {
        WriteConfig(OneUser(Guid.NewGuid(), "acc", "ref", Iso(Now.AddHours(1))));

        var reader = Create(() => true, _configPath);
        Assert.Null(reader.TryGetToken(Guid.NewGuid(), Now));
    }

    [Fact]
    public void TryGetToken_LinkedUserButEmptyAccessToken_ReturnsNull()
    {
        var userId = Guid.NewGuid();
        WriteConfig(OneUser(userId, string.Empty, "ref", Iso(Now.AddHours(1))));

        var reader = Create(() => true, _configPath);
        Assert.Null(reader.TryGetToken(userId, Now));
    }

    [Fact]
    public void TryGetToken_UnparseableExpiration_TreatedAsExpired()
    {
        var userId = Guid.NewGuid();
        WriteConfig(OneUser(userId, "acc", "ref", "not-a-date"));

        var reader = Create(() => true, _configPath);
        Assert.Null(reader.TryGetToken(userId, Now));
    }

    [Fact]
    public void TryGetToken_SelectsMatchingUserAmongMany()
    {
        var wanted = Guid.NewGuid();
        var other = Guid.NewGuid();
        WriteConfig(
            $"""
             <?xml version="1.0"?>
             <PluginConfiguration>
               <TraktUsers>
                 <TraktUser>
                   <AccessToken>other-acc</AccessToken>
                   <RefreshToken>other-ref</RefreshToken>
                   <LinkedMbUserId>{other}</LinkedMbUserId>
                   <AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration>
                 </TraktUser>
                 <TraktUser>
                   <AccessToken>wanted-acc</AccessToken>
                   <RefreshToken>wanted-ref</RefreshToken>
                   <LinkedMbUserId>{wanted}</LinkedMbUserId>
                   <AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration>
                 </TraktUser>
               </TraktUsers>
             </PluginConfiguration>
             """);

        var reader = Create(() => true, _configPath);
        var token = reader.TryGetToken(wanted, Now);

        Assert.NotNull(token);
        Assert.Equal("wanted-acc", token!.AccessToken);
    }

    [Fact]
    public void TryGetToken_MissingFile_ReturnsNull()
    {
        var reader = Create(() => true, _configPath); // nothing written
        Assert.Null(reader.TryGetToken(Guid.NewGuid(), Now));
    }

    [Fact]
    public void TryGetToken_NullConfigPath_ReturnsNull()
    {
        var reader = Create(() => true, configPath: null);
        Assert.Null(reader.TryGetToken(Guid.NewGuid(), Now));
    }

    [Fact]
    public void TryGetToken_EmptyUserId_ReturnsNull()
    {
        var userId = Guid.NewGuid();
        WriteConfig(OneUser(userId, "acc", "ref", Iso(Now.AddHours(1))));

        var reader = Create(() => true, _configPath);
        Assert.Null(reader.TryGetToken(Guid.Empty, Now));
    }

    [Fact]
    public void TryGetToken_MalformedXml_FailsClosedReturnsNull()
    {
        WriteConfig("<PluginConfiguration><TraktUsers><TraktUser></broken>");

        var reader = Create(() => true, _configPath);
        Assert.Null(reader.TryGetToken(Guid.NewGuid(), Now));
    }

    [Fact]
    public void TryGetToken_DoctypeXxeAttempt_RejectedReturnsNull()
    {
        // DTD processing is prohibited and the resolver is null, so an external-entity payload cannot be
        // expanded; parsing fails closed to null rather than reading a local file.
        WriteConfig(
            """
            <?xml version="1.0"?>
            <!DOCTYPE foo [ <!ENTITY xxe SYSTEM "file:///etc/passwd"> ]>
            <PluginConfiguration><TraktUsers><TraktUser>
              <AccessToken>&xxe;</AccessToken>
              <LinkedMbUserId>00000000-0000-0000-0000-000000000001</LinkedMbUserId>
            </TraktUser></TraktUsers></PluginConfiguration>
            """);

        var reader = Create(() => true, _configPath);
        var token = reader.TryGetToken(new Guid("00000000-0000-0000-0000-000000000001"), Now);
        Assert.Null(token);
    }

    [Fact]
    public void TryGetToken_IsReadOnly_LeavesConfigFileUnchanged()
    {
        var userId = Guid.NewGuid();
        var xml = OneUser(userId, "acc", "ref", Iso(Now.AddHours(1)));
        WriteConfig(xml);
        var before = File.ReadAllText(_configPath);

        var reader = Create(() => true, _configPath);
        _ = reader.TryGetToken(userId, Now);

        Assert.Equal(before, File.ReadAllText(_configPath));
    }

    [Fact]
    public void TryGetToken_BareLocalExpiration_InterpretedAsLocalNotUtc()
    {
        // The official plugin serializes DateTime.Now (local) and often with no offset. A bare timestamp must
        // be read against the LOCAL clock. Pick an expiry one hour in the local future and compare against the
        // matching absolute instant: it must be considered live.
        var userId = Guid.NewGuid();
        var localExpiry = DateTime.Now.AddHours(1);
        var bare = localExpiry.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture); // no offset
        WriteConfig(OneUser(userId, "acc-local", "ref", bare));

        var reader = Create(() => true, _configPath);
        var token = reader.TryGetToken(userId, DateTimeOffset.Now);

        Assert.NotNull(token);
        Assert.Equal("acc-local", token!.AccessToken);
    }

    [Fact]
    public void TryGetToken_BareLocalExpirationInPast_SkippedAsLocal()
    {
        var userId = Guid.NewGuid();
        var bare = DateTime.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        WriteConfig(OneUser(userId, "acc", "ref", bare));

        var reader = Create(() => true, _configPath);
        Assert.Null(reader.TryGetToken(userId, DateTimeOffset.Now));
    }

    [Fact]
    public void TryGetToken_NamespacedConfig_StillParsed()
    {
        // XmlSerializer output can carry a default namespace; the reader matches on LocalName so it stays
        // namespace-agnostic.
        var userId = Guid.NewGuid();
        WriteConfig(
            $"""
             <?xml version="1.0"?>
             <PluginConfiguration xmlns="http://schemas.example/trakt">
               <TraktUsers>
                 <TraktUser>
                   <AccessToken>ns-acc</AccessToken>
                   <RefreshToken>ns-ref</RefreshToken>
                   <LinkedMbUserId>{userId}</LinkedMbUserId>
                   <AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration>
                 </TraktUser>
               </TraktUsers>
             </PluginConfiguration>
             """);

        var reader = Create(() => true, _configPath);
        var token = reader.TryGetToken(userId, Now);

        Assert.NotNull(token);
        Assert.Equal("ns-acc", token!.AccessToken);
    }

    [Fact]
    public void GetLinkedUserIds_ReturnsOnlyUsersWithUsableUnexpiredTokens()
    {
        var live1 = Guid.NewGuid();
        var live2 = Guid.NewGuid();
        var expired = Guid.NewGuid();
        var noToken = Guid.NewGuid();
        WriteConfig(
            $"""
             <?xml version="1.0"?>
             <PluginConfiguration>
               <TraktUsers>
                 <TraktUser><AccessToken>a1</AccessToken><LinkedMbUserId>{live1}</LinkedMbUserId><AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration></TraktUser>
                 <TraktUser><AccessToken>a2</AccessToken><LinkedMbUserId>{live2}</LinkedMbUserId><AccessTokenExpiration>{Iso(Now.AddDays(1))}</AccessTokenExpiration></TraktUser>
                 <TraktUser><AccessToken>a3</AccessToken><LinkedMbUserId>{expired}</LinkedMbUserId><AccessTokenExpiration>{Iso(Now.AddMinutes(-1))}</AccessTokenExpiration></TraktUser>
                 <TraktUser><AccessToken></AccessToken><LinkedMbUserId>{noToken}</LinkedMbUserId><AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration></TraktUser>
               </TraktUsers>
             </PluginConfiguration>
             """);

        var reader = Create(() => true, _configPath);
        var ids = reader.GetLinkedUserIds(Now);

        Assert.Equal(2, ids.Count);
        Assert.Contains(live1, ids);
        Assert.Contains(live2, ids);
        Assert.DoesNotContain(expired, ids);
        Assert.DoesNotContain(noToken, ids);
    }

    [Fact]
    public void GetLinkedUserIds_MissingFile_ReturnsEmpty()
    {
        var reader = Create(() => true, _configPath); // nothing written
        Assert.Empty(reader.GetLinkedUserIds(Now));
    }

    [Fact]
    public void GetLinkedUserIds_MalformedXml_FailsClosedReturnsEmpty()
    {
        WriteConfig("<PluginConfiguration><TraktUsers><TraktUser></broken>");
        var reader = Create(() => true, _configPath);
        Assert.Empty(reader.GetLinkedUserIds(Now));
    }

    [Fact]
    public void GetLinkedUserIds_NullConfigPath_ReturnsEmpty()
    {
        var reader = Create(() => true, configPath: null);
        Assert.Empty(reader.GetLinkedUserIds(Now));
    }

    [Fact]
    public void GetLinkedUserIds_DuplicateLinkedUserId_DedupedToOne()
    {
        var user = Guid.NewGuid();
        WriteConfig(
            $"""
             <?xml version="1.0"?>
             <PluginConfiguration>
               <TraktUsers>
                 <TraktUser><AccessToken>a1</AccessToken><LinkedMbUserId>{user}</LinkedMbUserId><AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration></TraktUser>
                 <TraktUser><AccessToken>a2</AccessToken><LinkedMbUserId>{user}</LinkedMbUserId><AccessTokenExpiration>{Iso(Now.AddHours(2))}</AccessTokenExpiration></TraktUser>
               </TraktUsers>
             </PluginConfiguration>
             """);

        var reader = Create(() => true, _configPath);
        var ids = reader.GetLinkedUserIds(Now);

        var id = Assert.Single(ids);
        Assert.Equal(user, id);
    }

    [Fact]
    public void TryGetToken_WhitespaceAccessToken_ReturnsNull()
    {
        // A whitespace-only token would produce a malformed Authorization header, so it is treated as absent.
        var userId = Guid.NewGuid();
        WriteConfig(OneUser(userId, "   ", "ref", Iso(Now.AddHours(1))));

        var reader = Create(() => true, _configPath);
        Assert.Null(reader.TryGetToken(userId, Now));
    }

    [Fact]
    public void TryGetToken_InvalidLinkedUserId_EntrySkipped()
    {
        // A non-GUID LinkedMbUserId is dropped; a valid sibling entry is still returned.
        var good = Guid.NewGuid();
        WriteConfig(
            $"""
             <?xml version="1.0"?>
             <PluginConfiguration>
               <TraktUsers>
                 <TraktUser><AccessToken>bad</AccessToken><LinkedMbUserId>not-a-guid</LinkedMbUserId><AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration></TraktUser>
                 <TraktUser><AccessToken>good-tok</AccessToken><LinkedMbUserId>{good}</LinkedMbUserId><AccessTokenExpiration>{Iso(Now.AddHours(1))}</AccessTokenExpiration></TraktUser>
               </TraktUsers>
             </PluginConfiguration>
             """);

        var reader = Create(() => true, _configPath);
        var token = reader.TryGetToken(good, Now);

        Assert.NotNull(token);
        Assert.Equal("good-tok", token!.AccessToken);
    }

    [Fact]
    public void IsPresent_DelegateFalse_ReturnsFalse()
    {
        Assert.False(Create(() => false, _configPath).IsPresent());
    }

    [Fact]
    public void TryGetToken_OversizeConfig_FailsClosedReturnsNull()
    {
        // The hardened reader bounds the document; a pathologically large config must fail closed, not OOM.
        var userId = Guid.NewGuid();
        var filler = new string('x', 5 * 1024 * 1024); // > the 4MB MaxConfigBytes cap
        WriteConfig(OneUser(userId, "acc", "ref", Iso(Now.AddHours(1))) + $"<!-- {filler} -->");

        var reader = Create(() => true, _configPath);
        Assert.Null(reader.TryGetToken(userId, Now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Ctor_NullDependency_Throws(int index)
    {
        Func<bool> isPresent = () => true;
        var pluginLog = TestMockFactory.CreatePluginLogService();
        var logger = TestMockFactory.CreateLogger<OfficialTraktPluginReader>().Object;

        Assert.Throws<ArgumentNullException>(() => index switch
        {
            0 => new OfficialTraktPluginReader(null!, _configPath, pluginLog, logger),
            1 => new OfficialTraktPluginReader(isPresent, _configPath, null!, logger),
            _ => new OfficialTraktPluginReader(isPresent, _configPath, pluginLog, null!),
        });
    }
}
