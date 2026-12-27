using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SuDoBot.Web;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Models;
using SuDoBot.Web.Services;

var runner = new PortalTestSuite();
return await runner.RunAllAsync();

internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow = new(2026, 12, 5, 14, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
}

internal sealed class FakeDiscordPermissionState
{
    public string OwnerUserId { get; set; } = "900000000000000001";

    // userId -> set of guildIds the user currently manages
    public Dictionary<string, HashSet<string>> UserManagedGuilds { get; } = new(StringComparer.Ordinal);

    // guildId -> (GuildName, Channels)
    public Dictionary<string, (string Name, List<GuildChannelInfo> Channels)> InstalledGuilds { get; } = new(StringComparer.Ordinal);

    // guildId -> optional Categories, Roles, BotPermissions for Ticket Center tests
    public Dictionary<string, List<GuildCategoryInfo>> GuildCategories { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<GuildRoleInfo>> GuildRoles { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, GuildBotPermissionsInfo> GuildBotPerms { get; } = new(StringComparer.Ordinal);
}

internal sealed class FakeDiscordPermissionService(FakeDiscordPermissionState state) : IDiscordPermissionService
{
    public bool IsBotOwner(string? userId) =>
        !string.IsNullOrWhiteSpace(userId) &&
        string.Equals(userId.Trim(), state.OwnerUserId, StringComparison.Ordinal);

    public Task<IReadOnlyList<ManageableGuildDto>> GetManageableGuildsAsync(
        UserAuthContext user,
        CancellationToken ct = default)
    {
        if (!user.IsAuthenticated || !state.UserManagedGuilds.TryGetValue(user.UserId, out var allowedSet))
        {
            return Task.FromResult<IReadOnlyList<ManageableGuildDto>>([]);
        }

        var list = new List<ManageableGuildDto>();
        foreach (var guildId in allowedSet)
        {
            if (state.InstalledGuilds.TryGetValue(guildId, out var g))
            {
                list.Add(new ManageableGuildDto
                {
                    Id = guildId,
                    Name = g.Name,
                    RoleLabel = "Administrator"
                });
            }
        }

        return Task.FromResult<IReadOnlyList<ManageableGuildDto>>(
            list.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public Task<GuildAccessCheckResult> CheckGuildManageAccessAsync(
        UserAuthContext user,
        string guildId,
        CancellationToken ct = default)
    {
        if (!user.IsAuthenticated)
        {
            return Task.FromResult(new GuildAccessCheckResult(false, guildId, guildId, "尚未登入"));
        }

        if (!state.InstalledGuilds.TryGetValue(guildId, out var guild))
        {
            return Task.FromResult(new GuildAccessCheckResult(false, guildId, guildId, "SuDo_bot 未加入此伺服器"));
        }

        if (!state.UserManagedGuilds.TryGetValue(user.UserId, out var allowedSet) || !allowedSet.Contains(guildId))
        {
            return Task.FromResult(new GuildAccessCheckResult(false, guildId, guild.Name, "您不具備或已失去此伺服器的管理資格"));
        }

        return Task.FromResult(new GuildAccessCheckResult(true, guildId, guild.Name, null));
    }

    public Task<IReadOnlyList<GuildChannelInfo>?> TryGetLiveGuildChannelsAsync(
        string guildId,
        CancellationToken ct = default)
    {
        if (state.InstalledGuilds.TryGetValue(guildId, out var g))
        {
            return Task.FromResult<IReadOnlyList<GuildChannelInfo>?>(g.Channels);
        }
        return Task.FromResult<IReadOnlyList<GuildChannelInfo>?>(null);
    }

    public Task<ChannelValidationResult> ValidateWelcomeChannelAsync(
        string guildId,
        string channelId,
        CancellationToken ct = default)
    {
        if (!state.InstalledGuilds.TryGetValue(guildId, out var g))
        {
            return Task.FromResult(new ChannelValidationResult(false, "找不到目標伺服器"));
        }

        var ch = g.Channels.FirstOrDefault(c => c.Id == channelId);
        if (ch is null)
        {
            return Task.FromResult(new ChannelValidationResult(false, "指定的頻道不屬於此伺服器或不存在。"));
        }

        if (!ch.CanSendWelcomeMessage)
        {
            return Task.FromResult(new ChannelValidationResult(false, $"Bot 在頻道 #{ch.Name} 缺少發送訊息權限。"));
        }

        return Task.FromResult(new ChannelValidationResult(true, null));
    }

    public Task<ChannelValidationResult> ValidateGuildTextChannelBelongsToGuildAsync(
        string guildId,
        string channelId,
        CancellationToken ct = default)
    {
        if (!state.InstalledGuilds.TryGetValue(guildId, out var g))
        {
            return Task.FromResult(new ChannelValidationResult(false, "找不到目標伺服器"));
        }

        var ch = g.Channels.FirstOrDefault(c => c.Id == channelId);
        if (ch is null)
        {
            return Task.FromResult(new ChannelValidationResult(false, $"頻道 ID {channelId} 不屬於此伺服器或不存在。"));
        }

        return Task.FromResult(new ChannelValidationResult(true, null));
    }

    public Task<GuildTicketResourcesSnapshot?> TryGetLiveGuildTicketResourcesAsync(
        string guildId,
        CancellationToken ct = default)
    {
        if (!state.InstalledGuilds.TryGetValue(guildId, out var g))
        {
            return Task.FromResult<GuildTicketResourcesSnapshot?>(null);
        }

        state.GuildCategories.TryGetValue(guildId, out var cats);
        state.GuildRoles.TryGetValue(guildId, out var roles);
        state.GuildBotPerms.TryGetValue(guildId, out var perms);
        perms ??= new GuildBotPermissionsInfo
        {
            CanManageChannels = true,
            CanManageRoles = true,
            CanViewChannels = true,
            CanSendMessages = true,
            CanEmbedLinks = true
        };

        return Task.FromResult<GuildTicketResourcesSnapshot?>(
            new GuildTicketResourcesSnapshot(g.Channels, cats ?? [], roles ?? [], perms));
    }

    public async Task<ChannelValidationResult> ValidateTicketSettingsAsync(
        string guildId,
        SaveTicketSettingsRequest request,
        bool requireReadyForPublish,
        CancellationToken ct = default)
    {
        var rawLocale = request.PanelLocale?.Trim() ?? string.Empty;
        if (rawLocale.Length > 0 && rawLocale is not ("zh-TW" or "en-US" or "ja"))
        {
            return new ChannelValidationResult(false, "不支援的面板語系。");
        }

        if ((request.Categories ?? []).Count == 0)
        {
            return new ChannelValidationResult(false, "請至少設定一個工單分類。");
        }

        if (requireReadyForPublish && !(request.Categories ?? []).Any(c => c.Enabled))
        {
            return new ChannelValidationResult(false, "發布前請至少啟用一個工單分類。");
        }

        var resources = await TryGetLiveGuildTicketResourcesAsync(guildId, ct);
        if (resources is null)
        {
            return new ChannelValidationResult(false, "找不到目標伺服器資源。");
        }

        if (resources.BotPermissions is { CanManageChannels: false })
        {
            return new ChannelValidationResult(false, "Bot 缺少「管理頻道（Manage Channels）」權限，請至伺服器設定開啟。");
        }

        if (resources.BotPermissions is { CanManageRoles: false })
        {
            return new ChannelValidationResult(false, "Bot 缺少「管理身分組／權限（Manage Roles）」權限，請至伺服器設定開啟。");
        }

        var pCh = resources.Channels.FirstOrDefault(c => c.Id == (request.PanelChannelId?.Trim() ?? string.Empty));
        if (pCh is null || !pCh.CanSendWelcomeMessage)
        {
            return new ChannelValidationResult(false, "面板發布頻道不存在、不屬於此伺服器或 Bot 無權發送訊息。");
        }

        var openCat = resources.Categories.FirstOrDefault(c => c.Id == (request.OpenCategoryId?.Trim() ?? string.Empty));
        if (openCat is null || !openCat.CanManageCategory)
        {
            return new ChannelValidationResult(false, "工單建立分類不存在、不屬於此伺服器或不是 Discord 頻道分類。");
        }

        var archCat = resources.Categories.FirstOrDefault(c => c.Id == (request.ArchiveCategoryId?.Trim() ?? string.Empty));
        if (archCat is null || !archCat.CanManageCategory)
        {
            return new ChannelValidationResult(false, "結案封存分類不存在、不屬於此伺服器或不是 Discord 頻道分類。");
        }

        var roles = ChannelListNormalizer.Normalize(request.SupportRoleIds);
        if (roles.Count == 0 || roles.Any(r => r == guildId))
        {
            return new ChannelValidationResult(false, "請選擇至少一個有效的非 @everyone 客服身分組。");
        }

        var roleSet = new HashSet<string>(resources.Roles.Select(r => r.Id), StringComparer.Ordinal);
        if (roles.Any(r => !roleSet.Contains(r)))
        {
            return new ChannelValidationResult(false, "客服身分組包含不屬於此伺服器的角色 ID。");
        }

        return new ChannelValidationResult(true, null);
    }
}

internal sealed class TestHeaderAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TestHeaderAuth";
    public const string UserIdHeader = "X-Test-User-Id";
    public const string UsernameHeader = "X-Test-Username";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(UserIdHeader, out var uidValues) ||
            string.IsNullOrWhiteSpace(uidValues.ToString()))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var uid = uidValues.ToString().Trim();
        var uname = Request.Headers.TryGetValue(UsernameHeader, out var un) && !string.IsNullOrWhiteSpace(un.ToString())
            ? un.ToString().Trim()
            : $"User_{uid}";

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, uid),
            new Claim(ClaimTypes.Name, uname)
        };
        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

internal sealed class TestServerHarness : IAsyncDisposable
{
    public WebApplication App { get; }
    public HttpClient Client { get; }
    public FakeTimeProvider Time { get; }
    public FakeDiscordPermissionState Perms { get; }
    public string StateFilePath { get; }
    public string TempDir { get; }
    public const string SharedSecret = "aaaaaaaaaaaa";

    private TestServerHarness(
        WebApplication app,
        HttpClient client,
        FakeTimeProvider time,
        FakeDiscordPermissionState perms,
        string stateFilePath,
        string tempDir)
    {
        App = app;
        Client = client;
        Time = time;
        Perms = perms;
        StateFilePath = stateFilePath;
        TempDir = tempDir;
    }

    public static async Task<TestServerHarness> StartAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sudobot_portal_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var stateFilePath = Path.Combine(tempDir, "portal-state.json");

        var time = new FakeTimeProvider();
        var perms = new FakeDiscordPermissionState();

        var overrides = new Dictionary<string, string?>
        {
            ["Discord:ClientId"] = "000000000000",
            ["Discord:ClientSecret"] = "bbbbbbbbbbbb",
            ["Discord:OwnerId"] = perms.OwnerUserId,
            ["Discord:BotToken"] = "",
            ["Portal:SharedSecret"] = SharedSecret,
            ["Portal:StateFilePath"] = stateFilePath,
            ["Portal:HeartbeatTimeoutSeconds"] = "30",
            ["Logging:LogLevel:Default"] = "Error",
            ["Logging:LogLevel:Microsoft"] = "Error"
        };

        var app = PortalAppHost.BuildApp(
            args: ["--urls", "http://127.0.0.1:0"],
            configOverrides: overrides,
            configureTestServices: services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(time);

                services.RemoveAll<IDiscordPermissionService>();
                services.AddSingleton(perms);
                services.AddScoped<IDiscordPermissionService, FakeDiscordPermissionService>();

                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestHeaderAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestHeaderAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(TestHeaderAuthHandler.SchemeName, _ => { });
            },
            loadDotEnv: false);

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AllowAutoRedirect = false
        };
        var client = new HttpClient(handler) { BaseAddress = new Uri(address) };

        return new TestServerHarness(app, client, time, perms, stateFilePath, tempDir);
    }

    public async Task<string> FetchCsrfTokenAsync(string userId)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/");
        req.Headers.Add(TestHeaderAuthHandler.UserIdHeader, userId);
        using var resp = await Client.SendAsync(req);
        var html = await resp.Content.ReadAsStringAsync();
        var match = Regex.Match(html, """<meta\s+name="csrf-token"\s+content="([^"]+)"\s*/>""");
        if (!match.Success)
        {
            throw new InvalidOperationException($"CSRF token meta tag not found in HTML (HTTP {(int)resp.StatusCode}).");
        }
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
        if (Directory.Exists(TempDir))
        {
            try { Directory.Delete(TempDir, recursive: true); } catch { /* ignore */ }
        }
    }
}

internal sealed class PortalTestSuite
{
    private int _passed;
    private int _failed;

    public async Task<int> RunAllAsync()
    {
        Console.WriteLine("Running SuDoBot.Web automated tests...");

        await RunTestAsync("AC4_Unauthenticated_And_NoQualification_Access_Denied", TestUnauthenticatedAndGeneralUserAsync);
        await RunTestAsync("AC1_AC2_ServerAdmin_Isolation_And_OwnerRejection", TestServerAdminIsolationAndOwnerRejectionAsync);
        await RunTestAsync("AC3_DualQualification_ModeSwitch_NoExtraPrivilege", TestDualQualificationAndModeSwitchAsync);
        await RunTestAsync("AC4_RevokedGuildPermission_ImmediatelyRejected", TestLiveRevocationRejectedAsync);
        await RunTestAsync("AC5_AC6_VersionedApply_Disable_InvalidChannel_And_BotFailureRollback", TestVersionedApplyAndFailureRollbackAsync);
        await RunTestAsync("AC7_OwnerDashboard_States_Timeout_CorruptFile_And_ReadOnly", TestOwnerDashboardStatesAndReadOnlyAsync);
        await RunTestAsync("Security_InternalBotEndpoints_RequireSharedSecret", TestInternalBotSecretEnforcementAsync);
        await RunTestAsync("DiscordApiPermissionService_LivePermissions_And_ChannelOverwrites", TestDiscordApiPermissionServiceAsync);
        await RunTestAsync("Regression_SelectAThenB_LateAResponseIgnored_And_SaveDisabledWhileLoading", TestSelectAThenBOutOfOrderResponseRaceAsync);
        await RunTestAsync("SupabasePersistence_RestartRecovery_GuildIsolation_And_StaleBotProtection", TestSupabasePersistenceAndRestartRecoveryAsync);
        await RunTestAsync("Regression_InterleavedWrite_PreservesPendingVersion_And_UpdatesRemoveChannel", TestInterleavedWritePreservesPendingAndRemoveChannelAsync);
        await RunTestAsync("WelcomeReadRecovery_SbSecretAuth_DependencyFailure_EmptyState_And_Redaction", TestWelcomeReadRecoveryAndSbSecretAuthAsync);
        await RunTestAsync("ErpLayout_Roles_Navigation_UnsavedPrompt_And_FailureStates", TestErpLayoutWorkspacesAndInteractionsAsync);
        await RunTestAsync("GuildSettingsExpansion_LeaveAndMessageLogs_Permissions_States_SupabaseRestart_And_FrontendRace", TestGuildSettingsExpansionLeaveAndMessageLogsAsync);
        await RunTestAsync("TicketCenterMvp_Permissions_SavePublishSeparation_QueueFilters_SupabaseRestart_And_FrontendRace", TestTicketCenterMvpAsync);

        Console.WriteLine($"Summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private async Task RunTestAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
            Console.WriteLine(ex);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Assertion failed: {message}");
        }
    }

    private static async Task SeedTwoGuildsAsync(TestServerHarness h)
    {
        h.Perms.InstalledGuilds["1001"] = ("Alpha Server", [
            new GuildChannelInfo { Id = "1101", Name = "welcome", CanSendWelcomeMessage = true },
            new GuildChannelInfo { Id = "1102", Name = "general", CanSendWelcomeMessage = true },
            new GuildChannelInfo { Id = "1103", Name = "announcements-readonly", CanSendWelcomeMessage = false }
        ]);
        h.Perms.InstalledGuilds["2002"] = ("Beta Server", [
            new GuildChannelInfo { Id = "2201", Name = "lobby", CanSendWelcomeMessage = true }
        ]);

        using var syncReq = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync");
        syncReq.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
        syncReq.Content = JsonContent.Create(new BotSyncRequest
        {
            IsConnected = true,
            BotTag = "SuDo_bot#0001",
            Guilds =
            [
                new BotGuildSnapshot
                {
                    Id = "1001",
                    Name = "Alpha Server",
                    MemberCount = 42,
                    Channels = h.Perms.InstalledGuilds["1001"].Channels,
                    ActiveWelcome = new InitialWelcomeSeed
                    {
                        Enabled = true,
                        ChannelId = "1101",
                        WelcomeMessage = "Welcome {user}!"
                    }
                },
                new BotGuildSnapshot
                {
                    Id = "2002",
                    Name = "Beta Server",
                    MemberCount = 18,
                    Channels = h.Perms.InstalledGuilds["2002"].Channels,
                    ActiveWelcome = new InitialWelcomeSeed
                    {
                        Enabled = true,
                        ChannelId = "2201",
                        WelcomeMessage = "Welcome to Beta, {user}!"
                    }
                }
            ]
        });
        using var resp = await h.Client.SendAsync(syncReq);
        Assert(resp.StatusCode == HttpStatusCode.OK, "Initial bot sync must succeed");
    }

    private async Task TestUnauthenticatedAndGeneralUserAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        await SeedTwoGuildsAsync(h);

        // Unauthenticated landing page shows login button, not guild info
        var landing = await h.Client.GetAsync("/");
        var landingHtml = await landing.Content.ReadAsStringAsync();
        Assert(landing.StatusCode == HttpStatusCode.OK, "Landing should return 200");
        Assert(landingHtml.Contains("使用 Discord 帳號登入"), "Landing should prompt Discord login");
        Assert(!landingHtml.Contains("Alpha Server"), "Landing must not leak guild names");

        // Unauthenticated API endpoints return 401
        Assert((await h.Client.GetAsync("/api/me")).StatusCode == HttpStatusCode.Unauthorized, "/api/me 401");
        Assert((await h.Client.GetAsync("/api/owner/dashboard")).StatusCode == HttpStatusCode.Unauthorized, "/api/owner/dashboard 401");
        Assert((await h.Client.GetAsync("/api/guilds")).StatusCode == HttpStatusCode.Unauthorized, "/api/guilds 401");
        Assert((await h.Client.GetAsync("/api/guilds/1001/welcome")).StatusCode == HttpStatusCode.Unauthorized, "GET welcome 401");

        using var putUnauth = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/welcome")
        {
            Content = JsonContent.Create(new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "1102",
                WelcomeMessage = "Hacked"
            })
        };
        Assert((await h.Client.SendAsync(putUnauth)).StatusCode == HttpStatusCode.Unauthorized, "PUT welcome 401");

        // Logged-in general user with no server permissions and not owner
        const string generalUser = "300000000000000009";
        using var homeReq = new HttpRequestMessage(HttpMethod.Get, "/");
        homeReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, generalUser);
        using var homeResp = await h.Client.SendAsync(homeReq);
        var homeHtml = await homeResp.Content.ReadAsStringAsync();
        Assert(homeHtml.Contains("無可管理的伺服器或權限不足"), "General user should see insufficient permission message");

        using var ownerReq = new HttpRequestMessage(HttpMethod.Get, "/api/owner/dashboard");
        ownerReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, generalUser);
        Assert((await h.Client.SendAsync(ownerReq)).StatusCode == HttpStatusCode.Forbidden, "General user denied owner API");
    }

    private async Task TestServerAdminIsolationAndOwnerRejectionAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        await SeedTwoGuildsAsync(h);

        const string adminA = "400000000000000001";
        h.Perms.UserManagedGuilds[adminA] = ["1001"]; // Only manages Alpha Server (1001)

        var csrf = await h.FetchCsrfTokenAsync(adminA);

        // 1. Direct request to owner UI and owner API must be rejected with 403
        using (var ownerUiReq = new HttpRequestMessage(HttpMethod.Get, "/?mode=owner"))
        {
            ownerUiReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var ownerUiResp = await h.Client.SendAsync(ownerUiReq);
            Assert(ownerUiResp.StatusCode == HttpStatusCode.Forbidden, "Non-owner requesting /?mode=owner must get 403");
        }
        using (var ownerApiReq = new HttpRequestMessage(HttpMethod.Get, "/api/owner/dashboard"))
        {
            ownerApiReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var ownerApiResp = await h.Client.SendAsync(ownerApiReq);
            Assert(ownerApiResp.StatusCode == HttpStatusCode.Forbidden, "Non-owner requesting /api/owner/dashboard must get 403");
        }

        // 2. Guild list only includes Alpha Server (1001), NOT Beta Server (2002)
        using (var guildsReq = new HttpRequestMessage(HttpMethod.Get, "/api/guilds"))
        {
            guildsReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var guildsResp = await h.Client.SendAsync(guildsReq);
            var doc = await JsonDocument.ParseAsync(await guildsResp.Content.ReadAsStreamAsync());
            var arr = doc.RootElement.GetProperty("guilds");
            Assert(arr.GetArrayLength() == 1, "Only 1 manageable guild should be listed");
            Assert(arr[0].GetProperty("id").GetString() == "1001", "Listed guild must be 1001");
        }

        // 3. Direct GET & PUT to Beta Server (2002) are rejected with 403 and preserve Beta's original settings
        using (var getBeta = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/2002/welcome"))
        {
            getBeta.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            Assert((await h.Client.SendAsync(getBeta)).StatusCode == HttpStatusCode.Forbidden, "GET Beta must be 403");
        }

        using (var putBeta = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/2002/welcome"))
        {
            putBeta.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putBeta.Headers.Add("RequestVerificationToken", csrf);
            putBeta.Content = JsonContent.Create(new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "2201",
                WelcomeMessage = "Unauthorized overwrite!"
            });
            Assert((await h.Client.SendAsync(putBeta)).StatusCode == HttpStatusCode.Forbidden, "PUT Beta must be 403");
        }

        // Verify Beta's data is untouched by granting another user adminB access to 2002 and checking
        const string adminB = "400000000000000002";
        h.Perms.UserManagedGuilds[adminB] = ["2002"];
        using (var checkBeta = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/2002/welcome"))
        {
            checkBeta.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminB);
            var betaView = await (await h.Client.SendAsync(checkBeta)).Content.ReadFromJsonAsync<GuildWelcomeViewDto>();
            Assert(betaView?.AppliedConfig?.WelcomeMessage == "Welcome to Beta, {user}!", "Beta welcome message must remain original");
            Assert(betaView?.AppliedConfig?.ChannelId == "2201", "Beta welcome channel must remain 2201");
        }
    }

    private async Task TestDualQualificationAndModeSwitchAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        await SeedTwoGuildsAsync(h);

        var ownerId = h.Perms.OwnerUserId;
        // Owner manages ONLY Guild A (1001), NOT Guild B (2002)
        h.Perms.UserManagedGuilds[ownerId] = ["1001"];

        var csrf = await h.FetchCsrfTokenAsync(ownerId);

        // Both modes render 200 and contain mode switch links
        using (var serverModeReq = new HttpRequestMessage(HttpMethod.Get, "/?mode=server"))
        {
            serverModeReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            var resp = await h.Client.SendAsync(serverModeReq);
            var html = await resp.Content.ReadAsStringAsync();
            Assert(resp.StatusCode == HttpStatusCode.OK, "Server mode should return 200");
            Assert(html.Contains("?mode=owner"), "Dual-role user should see mode switch link to owner");
        }

        using (var ownerModeReq = new HttpRequestMessage(HttpMethod.Get, "/?mode=owner"))
        {
            ownerModeReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            var resp = await h.Client.SendAsync(ownerModeReq);
            var html = await resp.Content.ReadAsStringAsync();
            Assert(resp.StatusCode == HttpStatusCode.OK, "Owner mode should return 200");
            Assert(html.Contains("?mode=server"), "Dual-role user should see mode switch link to server");
        }

        // Switching mode / being Bot Owner does NOT grant access to Guild B (2002)
        using (var getBeta = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/2002/welcome"))
        {
            getBeta.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            Assert((await h.Client.SendAsync(getBeta)).StatusCode == HttpStatusCode.Forbidden, "Bot owner without Guild B admin must get 403 on Guild B");
        }
        using (var putBeta = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/2002/welcome"))
        {
            putBeta.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            putBeta.Headers.Add("RequestVerificationToken", csrf);
            putBeta.Content = JsonContent.Create(new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "2201",
                WelcomeMessage = "Owner bypass attempt"
            });
            Assert((await h.Client.SendAsync(putBeta)).StatusCode == HttpStatusCode.Forbidden, "Bot owner without Guild B admin must get 403 on PUT Guild B");
        }
    }

    private async Task TestLiveRevocationRejectedAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        await SeedTwoGuildsAsync(h);

        const string tempAdmin = "500000000000000001";
        h.Perms.UserManagedGuilds[tempAdmin] = ["1001"];
        var csrf = await h.FetchCsrfTokenAsync(tempAdmin);

        using (var okGet = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/welcome"))
        {
            okGet.Headers.Add(TestHeaderAuthHandler.UserIdHeader, tempAdmin);
            Assert((await h.Client.SendAsync(okGet)).StatusCode == HttpStatusCode.OK, "Initial GET while admin succeeds");
        }

        // Revoke Administrator permission on Guild A while user session is still active
        h.Perms.UserManagedGuilds[tempAdmin].Clear();

        using (var deniedGet = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/welcome"))
        {
            deniedGet.Headers.Add(TestHeaderAuthHandler.UserIdHeader, tempAdmin);
            Assert((await h.Client.SendAsync(deniedGet)).StatusCode == HttpStatusCode.Forbidden, "GET after permission loss must be 403");
        }

        using (var deniedPut = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/welcome"))
        {
            deniedPut.Headers.Add(TestHeaderAuthHandler.UserIdHeader, tempAdmin);
            deniedPut.Headers.Add("RequestVerificationToken", csrf);
            deniedPut.Content = JsonContent.Create(new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "1102",
                WelcomeMessage = "After revocation"
            });
            Assert((await h.Client.SendAsync(deniedPut)).StatusCode == HttpStatusCode.Forbidden, "PUT after permission loss must be 403");
        }
    }

    private async Task TestVersionedApplyAndFailureRollbackAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        await SeedTwoGuildsAsync(h);

        const string adminA = "600000000000000001";
        h.Perms.UserManagedGuilds[adminA] = ["1001"];
        var csrf = await h.FetchCsrfTokenAsync(adminA);

        // Check channel list only exposes sendable channels (1101, 1102) and NOT readonly 1103
        using (var initialGet = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/welcome"))
        {
            initialGet.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var initialView = await (await h.Client.SendAsync(initialGet)).Content.ReadFromJsonAsync<GuildWelcomeViewDto>();
            Assert(initialView!.SendableChannels.Count == 2, "Only 2 sendable channels should be returned");
            Assert(initialView.SendableChannels.All(c => c.Id != "1103"), "Readonly channel 1103 must be excluded");
            Assert(initialView.CurrentStatusText == "已套用", "Seeded config should show 已套用");
        }

        // Save valid new setting -> status becomes 等待套用 (v2), while AppliedConfig stays v1!
        GuildWelcomeViewDto? pendingView;
        using (var putValid = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/welcome"))
        {
            putValid.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putValid.Headers.Add("RequestVerificationToken", csrf);
            putValid.Content = JsonContent.Create(new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "1102",
                WelcomeMessage = "嗨 {user}，歡迎來到 {server}！"
            });
            var resp = await h.Client.SendAsync(putValid);
            Assert(resp.StatusCode == HttpStatusCode.OK, "Valid save returns 200");
            pendingView = await resp.Content.ReadFromJsonAsync<GuildWelcomeViewDto>();
        }

        Assert(pendingView!.CurrentStatusText == "等待套用", "Must show 等待套用 before Bot confirms");
        Assert(pendingView.LatestAttempt?.Version == 2, "New attempt version is 2");
        Assert(pendingView.AppliedConfig?.Version == 1, "AppliedConfig must remain v1 until Bot confirms");
        Assert(pendingView.AppliedConfig?.ChannelId == "1101", "AppliedConfig channel still 1101");

        // Bot sync fetches pending v2 directive and confirms ACK success
        using (var syncReq = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync"))
        {
            syncReq.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            syncReq.Content = JsonContent.Create(new BotSyncRequest
            {
                IsConnected = true,
                Guilds = [new BotGuildSnapshot { Id = "1001", Name = "Alpha Server", Channels = h.Perms.InstalledGuilds["1001"].Channels }]
            });
            var syncResp = await (await h.Client.SendAsync(syncReq)).Content.ReadFromJsonAsync<BotSyncResponse>();
            Assert(syncResp!.PendingDirectives.Count == 1, "Bot receives 1 pending directive");
            Assert(syncResp.PendingDirectives[0].Version == 2, "Pending directive version is 2");
        }

        using (var ackReq = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack"))
        {
            ackReq.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            ackReq.Content = JsonContent.Create(new BotAckRequest
            {
                GuildId = "1001",
                Version = 2,
                Success = true
            });
            Assert((await h.Client.SendAsync(ackReq)).StatusCode == HttpStatusCode.OK, "Bot ack returns 200");
        }

        // Now status is 已套用 and AppliedConfig is v2!
        using (var afterAckGet = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/welcome"))
        {
            afterAckGet.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var appliedView = await (await h.Client.SendAsync(afterAckGet)).Content.ReadFromJsonAsync<GuildWelcomeViewDto>();
            Assert(appliedView!.CurrentStatusText == "已套用", "Status becomes 已套用 after Bot confirms");
            Assert(appliedView.AppliedConfig?.Version == 2, "AppliedConfig promoted to v2");
            Assert(appliedView.AppliedConfig?.ChannelId == "1102", "AppliedConfig channel updated to 1102");
        }

        // Test Criterion 6A: Invalid / non-sendable channel rejected by backend on save, AppliedConfig stays v2
        using (var putInvalidCh = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/welcome"))
        {
            putInvalidCh.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putInvalidCh.Headers.Add("RequestVerificationToken", csrf);
            putInvalidCh.Content = JsonContent.Create(new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "1103", // Bot lacks send permission!
                WelcomeMessage = "Should be rejected"
            });
            var resp = await h.Client.SendAsync(putInvalidCh);
            Assert(resp.StatusCode == HttpStatusCode.BadRequest, "Readonly channel must be rejected with 400");
        }

        // Test Criterion 6B: Valid save (v3) followed by Bot apply failure -> 套用失敗 + reason, AppliedConfig stays v2!
        using (var putV3 = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/welcome"))
        {
            putV3.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putV3.Headers.Add("RequestVerificationToken", csrf);
            putV3.Content = JsonContent.Create(new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "1101",
                WelcomeMessage = "Attempt v3 before channel deleted"
            });
            Assert((await h.Client.SendAsync(putV3)).StatusCode == HttpStatusCode.OK, "v3 queued");
        }

        using (var failAck = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack"))
        {
            failAck.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            failAck.Content = JsonContent.Create(new BotAckRequest
            {
                GuildId = "1001",
                Version = 3,
                Success = false,
                Reason = "目標伺服器中找不到頻道 ID 1101（可能已被刪除）。"
            });
            Assert((await h.Client.SendAsync(failAck)).StatusCode == HttpStatusCode.OK, "Failure ack accepted");
        }

        // Simulate subsequent Bot heartbeat reporting v2 still active — must NOT erase Failed banner!
        using (var nextSync = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync"))
        {
            nextSync.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            nextSync.Content = JsonContent.Create(new BotSyncRequest
            {
                IsConnected = true,
                Guilds =
                [
                    new BotGuildSnapshot
                    {
                        Id = "1001",
                        Name = "Alpha Server",
                        Channels = h.Perms.InstalledGuilds["1001"].Channels,
                        ActiveWelcome = new InitialWelcomeSeed
                        {
                            Enabled = true,
                            ChannelId = "1102",
                            WelcomeMessage = "嗨 {user}，歡迎來到 {server}！",
                            AppliedVersion = 2
                        }
                    }
                ]
            });
            await h.Client.SendAsync(nextSync);
        }

        using (var failedGet = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/welcome"))
        {
            failedGet.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var failedView = await (await h.Client.SendAsync(failedGet)).Content.ReadFromJsonAsync<GuildWelcomeViewDto>();
            Assert(failedView!.CurrentStatusText == "套用失敗", "Must still show 套用失敗 after heartbeat");
            Assert(failedView.LatestAttempt?.FailureReason?.Contains("1101") == true, "Failure reason must be preserved");
            Assert(failedView.AppliedConfig?.Version == 2, "Previous working v2 must remain active");
            Assert(failedView.AppliedConfig?.ChannelId == "1102", "Previous working channel 1102 must remain active");
        }

        // Test disabling welcome message (v4: Enabled = false) -> 等待套用 -> Bot ACK -> 已套用
        using (var putDisable = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/welcome"))
        {
            putDisable.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putDisable.Headers.Add("RequestVerificationToken", csrf);
            putDisable.Content = JsonContent.Create(new SaveWelcomeSettingRequest
            {
                Enabled = false,
                ChannelId = "",
                WelcomeMessage = "嗨 {user}，歡迎來到 {server}！"
            });
            var resp = await h.Client.SendAsync(putDisable);
            Assert(resp.StatusCode == HttpStatusCode.OK, "Disabling welcome setting should succeed");
            var disablePending = await resp.Content.ReadFromJsonAsync<GuildWelcomeViewDto>();
            Assert(disablePending!.CurrentStatusText == "等待套用", "Disable shows 等待套用");
            Assert(disablePending.LatestAttempt?.Version == 4, "Disable attempt is v4");
        }

        using (var ackDisable = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack"))
        {
            ackDisable.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            ackDisable.Content = JsonContent.Create(new BotAckRequest { GuildId = "1001", Version = 4, Success = true });
            await h.Client.SendAsync(ackDisable);
        }

        using (var disabledGet = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/welcome"))
        {
            disabledGet.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var disabledView = await (await h.Client.SendAsync(disabledGet)).Content.ReadFromJsonAsync<GuildWelcomeViewDto>();
            Assert(disabledView!.CurrentStatusText == "已套用", "Disable confirmed as 已套用");
            Assert(disabledView.AppliedConfig?.Enabled == false, "AppliedConfig.Enabled is now false");
        }
    }

    private async Task TestOwnerDashboardStatesAndReadOnlyAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        var ownerId = h.Perms.OwnerUserId;

        // 1. Before any Bot sync: status = 未知, lastHeartbeat = 尚未回報
        using (var req1 = new HttpRequestMessage(HttpMethod.Get, "/api/owner/dashboard"))
        {
            req1.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            var d1 = await (await h.Client.SendAsync(req1)).Content.ReadFromJsonAsync<OwnerDashboardDto>();
            Assert(d1!.ConnectionStatus == "未知", "Before sync ConnectionStatus must be 未知");
            Assert(d1.LastHeartbeatDisplay == "尚未回報", "Before sync LastHeartbeatDisplay must be 尚未回報");
            Assert(d1.ReadOnly, "Dashboard must be marked ReadOnly");
        }

        // 2. After Bot sync + failure record: status = 已連線, guilds = 2, failure entry visible
        await SeedTwoGuildsAsync(h);
        const string adminA = "700000000000000001";
        h.Perms.UserManagedGuilds[adminA] = ["1001"];
        var csrf = await h.FetchCsrfTokenAsync(adminA);

        using (var putBad = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/welcome"))
        {
            putBad.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putBad.Headers.Add("RequestVerificationToken", csrf);
            putBad.Content = JsonContent.Create(new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "9999999",
                WelcomeMessage = "Invalid channel test"
            });
            await h.Client.SendAsync(putBad);
        }

        using (var req2 = new HttpRequestMessage(HttpMethod.Get, "/api/owner/dashboard"))
        {
            req2.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            var d2 = await (await h.Client.SendAsync(req2)).Content.ReadFromJsonAsync<OwnerDashboardDto>();
            Assert(d2!.ConnectionStatus == "已連線", "After connected sync status must be 已連線");
            Assert(d2.LastHeartbeatDisplay != "尚未回報", "LastHeartbeatDisplay must show timestamp");
            Assert(d2.JoinedGuilds.Count == 2, "JoinedGuilds should contain 2 guilds");
            Assert(d2.RecentFailures.Count == 1, "RecentFailures should contain recorded failure");
            Assert(d2.RecentFailures[0].GuildId == "1001", "Failure entry records target guild");
            Assert(!string.IsNullOrWhiteSpace(d2.RecentFailures[0].Reason), "Failure entry records diagnostic reason");
        }

        // 3. Heartbeat timeout (> 30s) -> status becomes 未知
        h.Time.Advance(TimeSpan.FromSeconds(35));
        using (var req3 = new HttpRequestMessage(HttpMethod.Get, "/api/owner/dashboard"))
        {
            req3.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            var d3 = await (await h.Client.SendAsync(req3)).Content.ReadFromJsonAsync<OwnerDashboardDto>();
            Assert(d3!.ConnectionStatus == "未知", "Stale heartbeat must transition ConnectionStatus to 未知");
        }

        // 4. Bot reports IsConnected = false -> status = 離線
        using (var offlineSync = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync"))
        {
            offlineSync.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            offlineSync.Content = JsonContent.Create(new BotSyncRequest { IsConnected = false, Guilds = [] });
            await h.Client.SendAsync(offlineSync);
        }
        using (var req4 = new HttpRequestMessage(HttpMethod.Get, "/api/owner/dashboard"))
        {
            req4.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            var d4 = await (await h.Client.SendAsync(req4)).Content.ReadFromJsonAsync<OwnerDashboardDto>();
            Assert(d4!.ConnectionStatus == "離線", "Explicit disconnected sync must show 離線");
        }

        // 5. Read-only enforcement: POST/PUT/DELETE to /api/owner/dashboard return 405
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
        {
            using var mutReq = new HttpRequestMessage(method, "/api/owner/dashboard");
            mutReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            Assert((await h.Client.SendAsync(mutReq)).StatusCode == HttpStatusCode.MethodNotAllowed, $"{method} /api/owner/dashboard must be 405");
        }

        // 6. Corrupt state file -> graceful fallback to 未知 / 尚未回報 / 無法讀取 (no fake zero)
        await File.WriteAllTextAsync(h.StateFilePath, "{corrupted-json", Encoding.UTF8);
        using (var req5 = new HttpRequestMessage(HttpMethod.Get, "/api/owner/dashboard"))
        {
            req5.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerId);
            var d5 = await (await h.Client.SendAsync(req5)).Content.ReadFromJsonAsync<OwnerDashboardDto>();
            Assert(d5!.ConnectionStatus == "未知", "Corrupt state file must degrade gracefully to 未知");
            Assert(d5.LastHeartbeatDisplay == "尚未回報", "Corrupt state file must degrade gracefully to 尚未回報");
            Assert(!d5.DataSourceAvailable, "Corrupt state file marks DataSourceAvailable = false");
            Assert(d5.GuildCountDisplay == "無法讀取", "Corrupt state file must display 無法讀取 instead of fake 0");
        }
    }

    private async Task TestInternalBotSecretEnforcementAsync()
    {
        await using var h = await TestServerHarness.StartAsync();

        // Missing secret
        var r1 = await h.Client.PostAsJsonAsync("/internal/bot/sync", new BotSyncRequest { IsConnected = true });
        Assert(r1.StatusCode == HttpStatusCode.Unauthorized, "Sync without secret must return 401");

        // Wrong secret
        using var r2Req = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack");
        r2Req.Headers.Add(PortalAppHost.BotSecretHeaderName, "wrong-secret");
        r2Req.Content = JsonContent.Create(new BotAckRequest { GuildId = "1001", Version = 1, Success = true });
        var r2 = await h.Client.SendAsync(r2Req);
        Assert(r2.StatusCode == HttpStatusCode.Unauthorized, "Ack with wrong secret must return 401");
    }

    private async Task TestDiscordApiPermissionServiceAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sudobot_perm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var mockHandler = new MockDiscordApiHandler();
            var factory = new SingleClientFactory(new HttpClient(mockHandler));

            var env = new MinimalHostEnv(tempDir);
            var fileBackend = new FileWelcomePersistenceBackend(
                Options.Create(new PortalRuntimeOptions { StateFilePath = Path.Combine(tempDir, "state.json") }),
                env);
            var store = new PortalStateStore(
                fileBackend,
                Options.Create(new PortalRuntimeOptions { StateFilePath = Path.Combine(tempDir, "state.json") }),
                new FakeTimeProvider(),
                LoggerFactory.Create(_ => { }).CreateLogger<PortalStateStore>());

            var svc = new DiscordApiPermissionService(
                factory,
                store,
                Options.Create(new DiscordOptions
                {
                    OwnerId = "999",
                    BotToken = "cccccccccccc",
                    ApiBaseUrl = "https://discord.test/api/v10"
                }),
                LoggerFactory.Create(_ => { }).CreateLogger<DiscordApiPermissionService>());

            // Guild Owner allowed
            var ownerCheck = await svc.CheckGuildManageAccessAsync(new UserAuthContext(true, "101", "OwnerUser", null), "5000");
            Assert(ownerCheck.Allowed, "Guild owner must be allowed");

            // Role with Administrator (0x8) allowed
            var adminCheck = await svc.CheckGuildManageAccessAsync(new UserAuthContext(true, "102", "AdminUser", null), "5000");
            Assert(adminCheck.Allowed, "Administrator role member must be allowed");

            // Regular member without Administrator denied
            var regularCheck = await svc.CheckGuildManageAccessAsync(new UserAuthContext(true, "103", "RegularUser", null), "5000");
            Assert(!regularCheck.Allowed, "Regular member without Administrator must be denied");

            // Channel permission overwrite evaluation:
            // ch 6001: Bot can view+send -> true
            // ch 6002: @everyone denies send_messages, Bot has no allow -> false
            // ch 6003: @everyone denies send_messages, Bot role allows send_messages -> true
            var channels = await svc.TryGetLiveGuildChannelsAsync("5000")
                ?? throw new InvalidOperationException("channels should not be null");
            Assert(channels.Count == 3, "Should parse 3 text channels (excluding voice)");
            Assert(channels.Single(c => c.Id == "6001").CanSendWelcomeMessage, "ch 6001 sendable");
            Assert(!channels.Single(c => c.Id == "6002").CanSendWelcomeMessage, "ch 6002 denied by @everyone overwrite");
            Assert(channels.Single(c => c.Id == "6003").CanSendWelcomeMessage, "ch 6003 re-allowed by Bot role overwrite");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    private async Task TestSelectAThenBOutOfOrderResponseRaceAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        await SeedTwoGuildsAsync(h);

        const string dualGuildAdmin = "800000000000000001";
        h.Perms.UserManagedGuilds[dualGuildAdmin] = ["1001", "2002"];

        string pageHtml;
        using (var pageReq = new HttpRequestMessage(HttpMethod.Get, "/?mode=server"))
        {
            pageReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, dualGuildAdmin);
            using var pageResp = await h.Client.SendAsync(pageReq);
            Assert(pageResp.StatusCode == HttpStatusCode.OK, "Server portal page must return 200");
            pageHtml = await pageResp.Content.ReadAsStringAsync();
        }

        var csrfMatch = Regex.Match(pageHtml, """<meta\s+name="csrf-token"\s+content="([^"]+)"\s*/>""");
        Assert(csrfMatch.Success, "CSRF meta tag must exist");
        var csrfToken = WebUtility.HtmlDecode(csrfMatch.Groups[1].Value);

        // Extract antiforgery cookie from HttpClientHandler so Node's live PUT carries matching cookie + token
        var serverUri = h.Client.BaseAddress!;
        var cookieHeader = string.Join(
            "; ",
            ((HttpClientHandler)GetFieldHandler(h)).CookieContainer
                .GetCookies(serverUri)
                .Cast<Cookie>()
                .Select(c => $"{c.Name}={c.Value}"));

        var scriptMatch = Regex.Match(pageHtml, @"<script>\s*([\s\S]*?)\s*</script>", RegexOptions.RightToLeft);
        Assert(scriptMatch.Success, "Portal inline script must exist in rendered HTML");
        var portalScript = scriptMatch.Groups[1].Value;

        var saveBtnInitiallyDisabled = Regex.IsMatch(
            pageHtml,
            @"<button[^>]*id=""save-welcome-btn""[^>]*\bdisabled\b",
            RegexOptions.IgnoreCase);

        var harnessJs = $$"""
            const baseUrl = {{JsonSerializer.Serialize(serverUri.ToString().TrimEnd('/'))}};
            const authUserId = {{JsonSerializer.Serialize(dualGuildAdmin)}};
            const csrfTokenValue = {{JsonSerializer.Serialize(csrfToken)}};
            const cookieHeader = {{JsonSerializer.Serialize(cookieHeader)}};
            const initialSaveDisabledAttr = {{(saveBtnInitiallyDisabled ? "true" : "false")}};

            class MockElement {
              constructor(tagName, id = '') {
                this.tagName = tagName.toUpperCase();
                this.id = id;
                this.className = '';
                this.textContent = '';
                this._value = '';
                this.checked = false;
                this.disabled = false;
                this.style = { opacity: '1' };
                this.children = [];
                this._listeners = new Map();
                this._attrs = new Map();
                const self = this;
                this.classList = {
                  add(...tokens) {
                    const set = new Set(self.className.split(/\s+/).filter(Boolean));
                    for (const t of tokens) set.add(t);
                    self.className = [...set].join(' ');
                  },
                  remove(...tokens) {
                    const set = new Set(self.className.split(/\s+/).filter(Boolean));
                    for (const t of tokens) set.delete(t);
                    self.className = [...set].join(' ');
                  },
                  contains(token) {
                    return self.className.split(/\s+/).filter(Boolean).includes(token);
                  }
                };
              }
              set innerHTML(val) {
                this._innerHTML = String(val);
                if (val === '') this.children = [];
              }
              get innerHTML() { return this._innerHTML || ''; }
              get value() {
                if (this.tagName === 'SELECT') {
                  if (this.children.some(c => c.value === this._value)) return this._value;
                  return this.children.length > 0 ? this.children[0].value : '';
                }
                return this._value;
              }
              set value(v) {
                this._value = String(v ?? '');
              }
              appendChild(child) {
                this.children.push(child);
                if (this.tagName === 'SELECT' && this.children.length === 1 && this._value === '') {
                  this._value = child.value;
                }
                return child;
              }
              setAttribute(k, v) { this._attrs.set(k, String(v)); }
              getAttribute(k) { return this._attrs.get(k) ?? null; }
              addEventListener(type, fn) {
                if (!this._listeners.has(type)) this._listeners.set(type, []);
                this._listeners.get(type).push(fn);
              }
              async dispatchAsync(type) {
                const list = this._listeners.get(type) || [];
                const ev = { type, preventDefault() {} };
                for (const fn of list) {
                  await fn(ev);
                }
              }
            }

            const elements = new Map();
            function reg(tag, id, init) {
              const el = new MockElement(tag, id);
              if (init) init(el);
              elements.set(id, el);
              return el;
            }

            const guildSelect = reg('select', 'guild-select', el => {
              const o0 = new MockElement('option'); o0.value = ''; el.appendChild(o0);
              const oA = new MockElement('option'); oA.value = '1001'; el.appendChild(oA);
              const oB = new MockElement('option'); oB.value = '2002'; el.appendChild(oB);
              el.value = '';
            });
            const panel = reg('section', 'guild-settings-panel', el => { el.className = 'card hidden'; });
            const panelTitle = reg('h2', 'panel-guild-title');
            const statusBadge = reg('span', 'apply-status-badge');
            const versionLabel = reg('span', 'apply-version-label');
            const uiAlert = reg('div', 'ui-alert', el => { el.className = 'alert hidden'; });
            const failureBox = reg('div', 'failure-box', el => { el.className = 'alert alert-error hidden'; });
            const appliedSummaryText = reg('span', 'applied-summary-text');
            const enabledTrue = reg('input', 'enabled-true', el => { el.checked = true; });
            const enabledFalse = reg('input', 'enabled-false', el => { el.checked = false; });
            const welcomeFields = reg('div', 'welcome-fields');
            const channelSelect = reg('select', 'channel-select');
            const messageInput = reg('textarea', 'welcome-message');
            const form = reg('form', 'welcome-form');
            const saveBtn = reg('button', 'save-welcome-btn', el => { el.disabled = initialSaveDisabledAttr; });
            const reloadBtn = reg('button', 'reload-guild-btn');

            const csrfMeta = new MockElement('meta');
            csrfMeta.setAttribute('content', csrfTokenValue);

            globalThis.document = {
              getElementById(id) { return elements.get(id) ?? null; },
              querySelector(sel) {
                if (sel === 'meta[name="csrf-token"]') return csrfMeta;
                return null;
              },
              createElement(tag) { return new MockElement(tag); }
            };

            function deferred() {
              let resolve, reject;
              const promise = new Promise((res, rej) => { resolve = res; reject = rej; });
              return { promise, resolve, reject };
            }

            const gateA = deferred();
            const gateB = deferred();
            const startedA = deferred();
            const startedB = deferred();
            let signalA = null;
            const putRequests = [];

            const realFetch = globalThis.fetch;
            globalThis.fetch = async function (input, init = {}) {
              const relUrl = String(input);
              const method = (init.method || 'GET').toUpperCase();
              const headers = Object.assign({}, init.headers || {}, {
                'X-Test-User-Id': authUserId,
                'Cookie': cookieHeader
              });

              if (method === 'PUT') {
                putRequests.push({ url: relUrl, body: init.body ? JSON.parse(init.body) : null });
                return await realFetch(baseUrl + relUrl, {
                  method,
                  headers,
                  body: init.body
                });
              }

              if (relUrl.includes('/1001/welcome') && !signalA) {
                signalA = init.signal || null;
              }

              // Fetch real response from Kestrel first, then control arrival order via gateA / gateB!
              const upstreamResp = await realFetch(baseUrl + relUrl, { method, headers });
              const rawText = await upstreamResp.text();

              if (relUrl.includes('/1001/welcome')) {
                startedA.resolve();
                await gateA.promise;
              } else if (relUrl.includes('/2002/welcome')) {
                startedB.resolve();
                await gateB.promise;
              }

              return {
                ok: upstreamResp.ok,
                status: upstreamResp.status,
                async json() { return JSON.parse(rawText); }
              };
            };

            // Prevent 3s background interval from keeping Node process alive
            const realSetInterval = globalThis.setInterval;
            globalThis.setInterval = (fn, ms) => {
              const t = realSetInterval(fn, ms);
              if (t && typeof t.unref === 'function') t.unref();
              return t;
            };

            // Load unmodified production script from PortalPageRenderer
            {{portalScript}}

            async function flushMicrotasks() {
              for (let i = 0; i < 10; i++) {
                await new Promise(r => setTimeout(r, 5));
              }
            }

            function assert(cond, msg) {
              if (!cond) {
                console.error('RACE_TEST_FAIL: ' + msg);
                process.exit(1);
              }
            }

            // 1. Select Guild A (1001)
            guildSelect.value = '1001';
            guildSelect.dispatchAsync('change');
            await startedA.promise;
            assert(saveBtn.disabled === true, 'Save button must be disabled while Guild A is loading');

            // 2. Rapidly switch to Guild B (2002) BEFORE Guild A responds
            guildSelect.value = '2002';
            guildSelect.dispatchAsync('change');
            assert(signalA !== null && signalA.aborted === true, 'Switching to Guild B must abort Guild A in-flight request');
            await startedB.promise;

            // Must disable save while Guild B is still loading, and ignore premature form submit
            assert(saveBtn.disabled === true, 'Save button must be disabled while Guild B is loading');
            await form.dispatchAsync('submit');
            assert(putRequests.length === 0, 'Submitting form before Guild B finishes loading must not send PUT');

            // 3. Guild B's response arrives FIRST
            gateB.resolve();
            await flushMicrotasks();

            assert(saveBtn.disabled === false, 'Save button must enable once Guild B finishes loading');
            assert(panelTitle.textContent.includes('Beta Server (2002)'), 'Title should show Beta Server after B arrives');
            assert(channelSelect.value === '2201', 'Channel select should be Beta channel 2201 after B arrives');
            assert(messageInput.value === 'Welcome to Beta, {user}!', 'Message should be Beta message after B arrives');

            // 4. Guild A's stale response arrives LAST
            gateA.resolve();
            await flushMicrotasks();

            assert(
              panelTitle.textContent.includes('Beta Server (2002)'),
              `Stale Guild A response overwrote panelTitle: ${panelTitle.textContent}`
            );
            assert(
              channelSelect.value === '2201',
              `Stale Guild A response overwrote channelSelect.value to '${channelSelect.value}'`
            );
            assert(
              messageInput.value === 'Welcome to Beta, {user}!',
              `Stale Guild A response overwrote messageInput.value to '${messageInput.value}'`
            );
            assert(saveBtn.disabled === false, 'Save button should remain enabled for loaded Guild B');

            // 5. Submit Save -> must send PUT to Guild B (2002) with Guild B's channel & data
            await form.dispatchAsync('submit');
            await flushMicrotasks();

            assert(putRequests.length === 1, `Expected exactly 1 PUT request, got ${putRequests.length}`);
            assert(putRequests[0].url === '/api/guilds/2002/welcome', `Expected PUT to 2002, got ${putRequests[0].url}`);
            assert(putRequests[0].body.channelId === '2201', `Expected PUT channelId 2201, got ${putRequests[0].body.channelId}`);
            assert(
              putRequests[0].body.welcomeMessage === 'Welcome to Beta, {user}!',
              `Expected Beta message in PUT body, got '${putRequests[0].body.welcomeMessage}'`
            );
            console.log('RACE_TEST_OK');
            process.exit(0);
            """;

        var psi = new ProcessStartInfo
        {
            FileName = "node",
            Arguments = "--input-type=module -",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start node process");
        await proc.StandardInput.WriteAsync(harnessJs);
        proc.StandardInput.Close();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert(
            proc.ExitCode == 0 && stdout.Contains("RACE_TEST_OK"),
            $"Frontend race test failed (exit {proc.ExitCode}). stderr: {stderr.Trim()} stdout: {stdout.Trim()}");

        // Also verify server-side state: Guild B got v2 Pending with channel 2201, while Guild A remained untouched at v1!
        using (var checkA = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/welcome"))
        {
            checkA.Headers.Add(TestHeaderAuthHandler.UserIdHeader, dualGuildAdmin);
            var viewA = await (await h.Client.SendAsync(checkA)).Content.ReadFromJsonAsync<GuildWelcomeViewDto>();
            Assert(viewA!.LatestAttempt?.Version == 1, "Guild A must remain at v1");
            Assert(viewA.AppliedConfig?.ChannelId == "1101", "Guild A channel must remain 1101");
        }

        using (var checkB = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/2002/welcome"))
        {
            checkB.Headers.Add(TestHeaderAuthHandler.UserIdHeader, dualGuildAdmin);
            var viewB = await (await h.Client.SendAsync(checkB)).Content.ReadFromJsonAsync<GuildWelcomeViewDto>();
            Assert(viewB!.LatestAttempt?.Version == 2, "Guild B should have v2 saved");
            Assert(viewB.LatestAttempt?.ChannelId == "2201", "Guild B pending channelId must be 2201");
            Assert(viewB.LatestAttempt?.WelcomeMessage == "Welcome to Beta, {user}!", "Guild B pending message must match Beta");
        }
    }

    private static HttpMessageHandler GetFieldHandler(TestServerHarness h)
    {
        var field = typeof(HttpMessageInvoker).GetField("_handler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Unable to inspect HttpClient handler");
        return (HttpMessageHandler)field.GetValue(h.Client)!;
    }

    private async Task TestSupabasePersistenceAndRestartRecoveryAsync()
    {
        // Shared in-memory PostgREST database surviving across multiple PortalStateStore / backend lifecycles
        var fakePostgRest = new InMemoryPostgRestHandler();
        var httpFactory = new SingleClientFactory(new HttpClient(fakePostgRest));
        var supabaseOpts = Options.Create(new SupabaseOptions
        {
            Url = "https://supabase.test",
            ServiceRoleKey = "dddddddddddd"
        });
        var runtimeOpts = Options.Create(new PortalRuntimeOptions { MaxFailureRecords = 50 });
        var time = new FakeTimeProvider();

        // --- Service Lifecycle #1 ---
        var backend1 = new SupabaseWelcomePersistenceBackend(httpFactory, supabaseOpts);
        var store1 = new PortalStateStore(
            backend1,
            runtimeOpts,
            time,
            LoggerFactory.Create(_ => { }).CreateLogger<PortalStateStore>());

        // Initial seed of Guild A (1001) and Guild B (2002)
        await store1.ProcessBotSyncAsync(new BotSyncRequest
        {
            IsConnected = true,
            BotTag = "SuDo_bot#0001",
            Guilds =
            [
                new BotGuildSnapshot
                {
                    Id = "1001",
                    Name = "Alpha",
                    Channels =
                    [
                        new GuildChannelInfo { Id = "1101", Name = "old", CanSendWelcomeMessage = true },
                        new GuildChannelInfo { Id = "1102", Name = "new", CanSendWelcomeMessage = true }
                    ],
                    ActiveWelcome = new InitialWelcomeSeed
                    {
                        Enabled = true,
                        ChannelId = "1101",
                        RemoveChannelId = "1109",
                        WelcomeMessage = "Welcome {user}!"
                    }
                },
                new BotGuildSnapshot
                {
                    Id = "2002",
                    Name = "Beta",
                    Channels = [new GuildChannelInfo { Id = "2201", Name = "beta-ch", CanSendWelcomeMessage = true }],
                    ActiveWelcome = new InitialWelcomeSeed
                    {
                        Enabled = true,
                        ChannelId = "2201",
                        WelcomeMessage = "Beta original {user}!"
                    }
                }
            ]
        });

        // Modify Guild A -> v2 Pending -> Bot ACK success -> Applied v2
        var savedA = await store1.SavePendingWelcomeAsync(
            "1001",
            "Alpha",
            new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "1102",
                WelcomeMessage = "Persisted Alpha {user} at {server}!"
            },
            "admin-user");
        Assert(savedA.LatestAttempt?.Version == 2, "Guild A pending version is 2");

        var ackOk = await store1.ProcessBotAckAsync(new BotAckRequest
        {
            GuildId = "1001",
            Version = 2,
            Success = true
        });
        Assert(ackOk, "Bot ACK for v2 succeeded");

        // Record a failed v3 attempt on Guild A so failure history is stored in Supabase
        await store1.SavePendingWelcomeAsync(
            "1001",
            "Alpha",
            new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "1101",
                WelcomeMessage = "Will fail v3"
            },
            "admin-user");
        await store1.ProcessBotAckAsync(new BotAckRequest
        {
            GuildId = "1001",
            Version = 3,
            Success = false,
            Reason = "Bot 缺少頻道發訊權限"
        });

        // --- Service Lifecycle #2 (Fresh backend & store instance simulating Web + Bot restart!) ---
        var backend2 = new SupabaseWelcomePersistenceBackend(httpFactory, supabaseOpts);
        var store2 = new PortalStateStore(
            backend2,
            runtimeOpts,
            time,
            LoggerFactory.Create(_ => { }).CreateLogger<PortalStateStore>());

        // Simulate restarted Bot syncing with stale unversioned local JSON (ChannelId = 1101, AppliedVersion = null)
        var syncAfterRestart = await store2.ProcessBotSyncAsync(new BotSyncRequest
        {
            IsConnected = true,
            BotTag = "SuDo_bot#0001",
            Guilds =
            [
                new BotGuildSnapshot
                {
                    Id = "1001",
                    Name = "Alpha",
                    Channels =
                    [
                        new GuildChannelInfo { Id = "1101", Name = "old", CanSendWelcomeMessage = true },
                        new GuildChannelInfo { Id = "1102", Name = "new", CanSendWelcomeMessage = true }
                    ],
                    ActiveWelcome = new InitialWelcomeSeed
                    {
                        Enabled = true,
                        ChannelId = "1101",
                        WelcomeMessage = "Welcome {user}!",
                        AppliedVersion = null
                    }
                },
                new BotGuildSnapshot
                {
                    Id = "2002",
                    Name = "Beta",
                    Channels = [new GuildChannelInfo { Id = "2201", Name = "beta-ch", CanSendWelcomeMessage = true }],
                    ActiveWelcome = new InitialWelcomeSeed
                    {
                        Enabled = true,
                        ChannelId = "2201",
                        WelcomeMessage = "Beta original {user}!",
                        AppliedVersion = null
                    }
                }
            ]
        });

        // Verify restarted Web did NOT let stale Bot JSON overwrite Guild A's v2, AND returned authoritative v2 to Bot!
        var authA = syncAfterRestart.AuthoritativeApplied.Single(x => x.GuildId == "1001");
        Assert(authA.Version == 2, "Authoritative applied version for Guild A must remain 2 after restart");
        Assert(authA.ChannelId == "1102", "Authoritative channel for Guild A must remain 1102");
        Assert(authA.RemoveChannelId == "1109", "MemberRemoveChannel 1109 must be preserved in Supabase");
        Assert(authA.WelcomeMessage == "Persisted Alpha {user} at {server}!", "Authoritative message must remain v2");

        var viewAAfterRestart = await store2.GetGuildWelcomeViewAsync("1001", "Alpha");
        Assert(viewAAfterRestart.AppliedConfig?.Version == 2, "Guild A AppliedConfig is v2 after restart");
        Assert(viewAAfterRestart.CurrentStatusText == "套用失敗", "Guild A v3 failure status also survived restart");

        var viewBAfterRestart = await store2.GetGuildWelcomeViewAsync("2002", "Beta");
        Assert(viewBAfterRestart.AppliedConfig?.Version == 1, "Guild B stayed isolated at v1");
        Assert(viewBAfterRestart.AppliedConfig?.ChannelId == "2201", "Guild B channel stayed 2201");
        Assert(viewBAfterRestart.AppliedConfig?.WelcomeMessage == "Beta original {user}!", "Guild B message stayed original");

        var ownerAfterRestart = await store2.GetOwnerDashboardAsync();
        Assert(ownerAfterRestart.ConnectionStatus == "已連線", "Owner dashboard shows 已連線 after post-restart sync");
        Assert(ownerAfterRestart.RecentFailures.Count == 1, "Persisted failure record loaded from Supabase");
        Assert(ownerAfterRestart.RecentFailures[0].Reason.Contains("發訊權限"), "Persisted failure reason intact");
        Assert(fakePostgRest.RawWelcomeTableUpsertCount == 0, "Runtime must never issue full-row welcome_guild_settings upserts");
    }

    private async Task TestInterleavedWritePreservesPendingAndRemoveChannelAsync()
    {
        var fakePostgRest = new InMemoryPostgRestHandler();
        var client = new HttpClient(fakePostgRest);
        var httpFactory = new SingleClientFactory(client);
        var supabaseOpts = Options.Create(new SupabaseOptions
        {
            Url = "https://supabase.test",
            ServiceRoleKey = "dddddddddddd"
        });
        var runtimeOpts = Options.Create(new PortalRuntimeOptions { MaxFailureRecords = 50 });
        var time = new FakeTimeProvider();

        var backend = new SupabaseWelcomePersistenceBackend(httpFactory, supabaseOpts);
        var store = new PortalStateStore(
            backend,
            runtimeOpts,
            time,
            LoggerFactory.Create(_ => { }).CreateLogger<PortalStateStore>());

        // 1. Initial v1 state on Guild 1001
        await store.ProcessBotSyncAsync(new BotSyncRequest
        {
            IsConnected = true,
            BotTag = "SuDo_bot#0001",
            Guilds =
            [
                new BotGuildSnapshot
                {
                    Id = "1001",
                    Name = "Alpha",
                    Channels =
                    [
                        new GuildChannelInfo { Id = "1101", Name = "welcome-v1", CanSendWelcomeMessage = true },
                        new GuildChannelInfo { Id = "1102", Name = "welcome-v2", CanSendWelcomeMessage = true }
                    ],
                    ActiveWelcome = new InitialWelcomeSeed
                    {
                        Enabled = true,
                        ChannelId = "1101",
                        RemoveChannelId = "1108",
                        WelcomeMessage = "Initial v1 {user}!",
                        AppliedVersion = 1
                    }
                }
            ]
        });

        // Simulate Step 1: Bot reads Guild 1001 snapshot at t1 (seeing v1, remove_channel = 1108)
        using (var botReadReq = new HttpRequestMessage(HttpMethod.Get, "https://supabase.test/rest/v1/welcome_guild_settings?guild_id=eq.1001&select=*&limit=1"))
        {
            botReadReq.Headers.TryAddWithoutValidation("apikey", "dddddddddddd");
            botReadReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "dddddddddddd");
            using var botReadResp = await client.SendAsync(botReadReq);
            Assert(botReadResp.StatusCode == HttpStatusCode.OK, "Bot t1 snapshot read succeeds");
        }

        // Simulate Step 2: Web Portal saves a new Pending v2 ("等待套用") at t2
        var pendingV2 = await store.SavePendingWelcomeAsync(
            "1001",
            "Alpha",
            new SaveWelcomeSettingRequest
            {
                Enabled = true,
                ChannelId = "1102",
                WelcomeMessage = "New Pending v2 {user}!"
            },
            "web-admin");
        Assert(pendingV2.CurrentStatusText == "等待套用", "Web saved v2 as 等待套用");
        Assert(pendingV2.LatestAttempt?.Version == 2, "Web allocated atomic version 2");

        // Simulate Step 3A: Bot executes /set_remove_ch (updating leave channel to 1199) at t3 after t2
        using (var removeRpcReq = new HttpRequestMessage(HttpMethod.Post, "https://supabase.test/rest/v1/rpc/set_guild_remove_channel"))
        {
            removeRpcReq.Headers.TryAddWithoutValidation("apikey", "dddddddddddd");
            removeRpcReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "dddddddddddd");
            removeRpcReq.Content = JsonContent.Create(new
            {
                p_guild_id = "1001",
                p_remove_channel_id = "1199"
            });
            using var removeRpcResp = await client.SendAsync(removeRpcReq);
            Assert(removeRpcResp.IsSuccessStatusCode, "RPC set_guild_remove_channel must succeed");
        }

        // Simulate Step 3B: Bot also sends a stale v1-based /set_join_ch RPC (p_expected_base_version = 1) AND stale ACK(v1)
        using (var staleSlashReq = new HttpRequestMessage(HttpMethod.Post, "https://supabase.test/rest/v1/rpc/apply_slash_join_channel"))
        {
            staleSlashReq.Headers.TryAddWithoutValidation("apikey", "dddddddddddd");
            staleSlashReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "dddddddddddd");
            staleSlashReq.Content = JsonContent.Create(new
            {
                p_guild_id = "1001",
                p_channel_id = "1105",
                p_expected_base_version = 1
            });
            using var staleSlashResp = await client.SendAsync(staleSlashReq);
            Assert(staleSlashResp.IsSuccessStatusCode, "RPC apply_slash_join_channel returns current row cleanly");
        }

        var staleAckApplied = await store.ProcessBotAckAsync(new BotAckRequest
        {
            GuildId = "1001",
            Version = 1,
            Success = true
        });
        Assert(!staleAckApplied, "Stale ACK for v1 must be rejected when v2 is Pending");

        // Verify Step 4: v2 is STILL Pending ("等待套用") AND leave channel is updated to "1199"!
        var viewAfterInterleave = await store.GetGuildWelcomeViewAsync("1001", "Alpha");
        Assert(viewAfterInterleave.CurrentStatusText == "等待套用", "v2 must still be 等待套用 after interleaved Bot writes");
        Assert(viewAfterInterleave.LatestAttempt?.Version == 2, "LatestAttempt version must remain 2");
        Assert(viewAfterInterleave.LatestAttempt?.Status == "Pending", "LatestAttempt status must remain Pending");
        Assert(viewAfterInterleave.LatestAttempt?.ChannelId == "1102", "Pending channelId must remain 1102");
        Assert(viewAfterInterleave.LatestAttempt?.WelcomeMessage == "New Pending v2 {user}!", "Pending message must remain intact");

        var syncCheck = await store.ProcessBotSyncAsync(new BotSyncRequest
        {
            IsConnected = true,
            Guilds =
            [
                new BotGuildSnapshot
                {
                    Id = "1001",
                    Name = "Alpha",
                    Channels =
                    [
                        new GuildChannelInfo { Id = "1101", Name = "welcome-v1", CanSendWelcomeMessage = true },
                        new GuildChannelInfo { Id = "1102", Name = "welcome-v2", CanSendWelcomeMessage = true }
                    ]
                }
            ]
        });
        Assert(syncCheck.PendingDirectives.Count == 1 && syncCheck.PendingDirectives[0].Version == 2, "Bot sync still receives Pending v2 directive");
        Assert(syncCheck.AuthoritativeApplied.Single(a => a.GuildId == "1001").RemoveChannelId == "1199", "Leave channel 1199 must be preserved and returned");
    }

    private async Task TestWelcomeReadRecoveryAndSbSecretAuthAsync()
    {
        var sbSecretKey = "sb_" + "secret_" + new string('a', 12);
        var clientSecret = "bbbbbbbbbbbb";
        var sharedSecret = "aaaaaaaaaaaa";

        var fakePostgRest = new InMemoryPostgRestHandler { ExpectedApiKey = sbSecretKey };
        var sbHttpClient = new HttpClient(fakePostgRest);
        var logCollector = new CollectingLoggerProvider();

        var tempDir = Path.Combine(Path.GetTempPath(), $"sudobot_recovery_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var time = new FakeTimeProvider();
        var perms = new FakeDiscordPermissionState();
        perms.InstalledGuilds["1001"] = ("Alpha Server", [new GuildChannelInfo { Id = "1101", Name = "welcome-a", CanSendWelcomeMessage = true }]);
        perms.InstalledGuilds["3003"] = ("FirstTime Server", [new GuildChannelInfo { Id = "3301", Name = "general-new", CanSendWelcomeMessage = true }]);
        perms.InstalledGuilds["9999"] = ("Unmanaged Server", [new GuildChannelInfo { Id = "9901", Name = "secret-ch", CanSendWelcomeMessage = true }]);
        perms.UserManagedGuilds["admin-1"] = ["1001", "3003"];
        perms.UserManagedGuilds["regular-user"] = [];

        var overrides = new Dictionary<string, string?>
        {
            ["Discord:ClientId"] = "000000000000",
            ["Discord:ClientSecret"] = clientSecret,
            ["Discord:OwnerId"] = perms.OwnerUserId,
            ["Discord:BotToken"] = "",
            ["Supabase:Url"] = "\"https://supabase.test/rest/v1/\"",
            ["Supabase:ServiceRoleKey"] = $"\"{sbSecretKey}\"",
            ["Portal:SharedSecret"] = sharedSecret,
            ["Portal:StateFilePath"] = Path.Combine(tempDir, "portal-state.json"),
            ["Logging:LogLevel:Default"] = "Warning"
        };

        var app = PortalAppHost.BuildApp(
            args: ["--urls", "http://127.0.0.1:0"],
            configOverrides: overrides,
            configureTestServices: services =>
            {
                services.AddLogging(lb => lb.AddProvider(logCollector));

                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(time);

                services.RemoveAll<IDiscordPermissionService>();
                services.AddSingleton(perms);
                services.AddScoped<IDiscordPermissionService, FakeDiscordPermissionService>();

                services.RemoveAll<IWelcomePersistenceBackend>();
                services.AddSingleton<IWelcomePersistenceBackend>(sp =>
                    new SupabaseWelcomePersistenceBackend(
                        new SingleClientFactory(sbHttpClient),
                        sp.GetRequiredService<IOptions<SupabaseOptions>>()));

                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestHeaderAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestHeaderAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(TestHeaderAuthHandler.SchemeName, _ => { });
            },
            loadDotEnv: false);

        await app.StartAsync();
        try
        {
            var baseUrl = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            var cookieContainer = new CookieContainer();
            using var http = new HttpClient(new HttpClientHandler
            {
                UseCookies = true,
                CookieContainer = cookieContainer,
                AllowAutoRedirect = false
            })
            {
                BaseAddress = new Uri(baseUrl)
            };

            // 1. Seed Guild 1001 with existing config via Bot sync, while Guild 3003 remains unconfigured (first-time empty state!)
            using (var syncReq = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync"))
            {
                syncReq.Headers.Add(PortalAppHost.BotSecretHeaderName, sharedSecret);
                syncReq.Content = JsonContent.Create(new BotSyncRequest
                {
                    IsConnected = true,
                    BotTag = "SuDo_bot#0001",
                    Guilds =
                    [
                        new BotGuildSnapshot
                        {
                            Id = "1001",
                            Name = "Alpha Server",
                            MemberCount = 25,
                            Channels = [new GuildChannelInfo { Id = "1101", Name = "welcome-a", CanSendWelcomeMessage = true }],
                            ActiveWelcome = new InitialWelcomeSeed
                            {
                                Enabled = true,
                                ChannelId = "1101",
                                WelcomeMessage = "Existing Alpha {user}!",
                                AppliedVersion = 1
                            }
                        },
                        new BotGuildSnapshot
                        {
                            Id = "3003",
                            Name = "FirstTime Server",
                            MemberCount = 10,
                            Channels = [new GuildChannelInfo { Id = "3301", Name = "general-new", CanSendWelcomeMessage = true }],
                            ActiveWelcome = null
                        }
                    ]
                });
                using var syncResp = await http.SendAsync(syncReq);
                Assert(syncResp.StatusCode == HttpStatusCode.OK, $"Bot sync with sb_secret_ key must succeed (got {(int)syncResp.StatusCode})");
            }
            Assert(fakePostgRest.SawAuthorizationHeaderCount == 0, "Opaque sb_secret_ requests must NOT send Authorization: Bearer header");

            // 2. Verify unauthorized & non-admin users are still rejected (401 / 403)
            using (var unauthResp = await http.GetAsync("/api/guilds/1001/welcome"))
            {
                Assert(unauthResp.StatusCode == HttpStatusCode.Unauthorized, "Unauthenticated welcome read rejected with 401");
            }
            using (var regReq = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/welcome"))
            {
                regReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, "regular-user");
                using var regResp = await http.SendAsync(regReq);
                Assert(regResp.StatusCode == HttpStatusCode.Forbidden, "Regular non-admin user rejected with 403");
            }
            using (var crossReq = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/9999/welcome"))
            {
                crossReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, "admin-1");
                using var crossResp = await http.SendAsync(crossReq);
                Assert(crossResp.StatusCode == HttpStatusCode.Forbidden, "Admin querying unmanaged server rejected with 403");
            }

            // 3. Fetch server portal HTML + CSRF cookie for admin-1
            string pageHtml;
            string csrfToken;
            string cookieHeader;
            using (var pageReq = new HttpRequestMessage(HttpMethod.Get, "/"))
            {
                pageReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, "admin-1");
                using var pageResp = await http.SendAsync(pageReq);
                Assert(pageResp.StatusCode == HttpStatusCode.OK, "Admin server portal renders 200 OK");
                pageHtml = await pageResp.Content.ReadAsStringAsync();
                var m = Regex.Match(pageHtml, """<meta\s+name="csrf-token"\s+content="([^"]+)"\s*/>""");
                Assert(m.Success, "CSRF meta token rendered");
                csrfToken = WebUtility.HtmlDecode(m.Groups[1].Value);
                cookieHeader = cookieContainer.GetCookieHeader(new Uri(baseUrl));
            }

            // 4. Inject upstream Supabase failure (deliberately echoing secret strings in upstream body to test redaction!)
            fakePostgRest.FaultInjector = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        code = "PGRST301",
                        message = $"JWSError JWSInvalidCompact for Bearer {sbSecretKey} and secret {sharedSecret}"
                    }),
                    Encoding.UTF8,
                    "application/json")
            };

            using (var failReq = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/welcome"))
            {
                failReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, "admin-1");
                using var failResp = await http.SendAsync(failReq);
                Assert(failResp.StatusCode == HttpStatusCode.ServiceUnavailable, $"Upstream failure returns controlled 503 (got {(int)failResp.StatusCode})");
                var failBody = await failResp.Content.ReadAsStringAsync();
                Assert(failBody.Contains("暫時無法讀取設定", StringComparison.Ordinal), "Error response contains 暫時無法讀取設定");
                Assert(!failBody.Contains(sbSecretKey, StringComparison.Ordinal), "Error response must NOT leak sb_secret_ key");
                Assert(!failBody.Contains(sharedSecret, StringComparison.Ordinal), "Error response must NOT leak shared secret");
                Assert(!failBody.Contains(clientSecret, StringComparison.Ordinal), "Error response must NOT leak client secret");
            }

            var allLogs = string.Join("\n", logCollector.Entries);
            Assert(allLogs.Contains("UpstreamStatus=401", StringComparison.Ordinal), "Logs record upstream HTTP status 401");
            Assert(allLogs.Contains("PGRST301", StringComparison.Ordinal), "Logs record upstream PostgREST code PGRST301");
            Assert(!allLogs.Contains(sbSecretKey, StringComparison.Ordinal), "Runtime logs must redact sb_secret_ key");
            Assert(!allLogs.Contains(sharedSecret, StringComparison.Ordinal), "Runtime logs must redact shared secret");
            Assert(!allLogs.Contains(clientSecret, StringComparison.Ordinal), "Runtime logs must redact client secret");

            // 5. Execute unmodified production frontend JS via Node:
            //    (a) While FaultInjector is active -> exits loading state, displays 暫時無法讀取設定 & 無法確認, disables save, enables reload
            //    (b) Also verifies raw HTTP 500 response leaves loading state identically
            //    (c) Restores Supabase dependency (via test control header) -> reload succeeds on 1001, and first-time empty state 3003 saves & applies!
            fakePostgRest.FaultInjector = req =>
            {
                if (fakePostgRest.SimulateRecovered)
                {
                    return null;
                }

                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"code":"57P03","message":"cannot connect now"}""", Encoding.UTF8, "application/json")
                };
            };

            var scriptMatch = Regex.Match(pageHtml, "<script>([\\s\\S]*?)</script>", RegexOptions.IgnoreCase);
            Assert(scriptMatch.Success, "Server portal script block exists");
            var portalScript = scriptMatch.Groups[1].Value;

            var nodeScript = $$"""
                const baseUrl = {{JsonSerializer.Serialize(baseUrl.TrimEnd('/'))}};
                const csrfTokenValue = {{JsonSerializer.Serialize(csrfToken)}};
                const cookieHeader = {{JsonSerializer.Serialize(cookieHeader)}};

                class MockElement {
                  constructor(tagName, id = '') {
                    this.tagName = tagName.toUpperCase();
                    this.id = id;
                    this.className = '';
                    this.textContent = '';
                    this._innerHTML = '';
                    this._value = '';
                    this.disabled = false;
                    this.checked = false;
                    this.style = {};
                    this.children = [];
                    this._attrs = new Map();
                    this._listeners = new Map();
                    this.classList = {
                      add: (...cls) => {
                        const set = new Set(this.className.split(/\s+/).filter(Boolean));
                        for (const c of cls) set.add(c);
                        this.className = [...set].join(' ');
                      },
                      remove: (...cls) => {
                        const set = new Set(this.className.split(/\s+/).filter(Boolean));
                        for (const c of cls) set.delete(c);
                        this.className = [...set].join(' ');
                      },
                      contains: (c) => this.className.split(/\s+/).filter(Boolean).includes(c)
                    };
                  }
                  get innerHTML() { return this._innerHTML; }
                  set innerHTML(v) {
                    this._innerHTML = String(v);
                    if (v === '') {
                      this.children = [];
                      if (this.tagName === 'SELECT') this._value = '';
                    }
                  }
                  get value() { return this._value; }
                  set value(v) { this._value = String(v ?? ''); }
                  appendChild(child) {
                    this.children.push(child);
                    if (this.tagName === 'SELECT' && this.children.length === 1 && this._value === '') {
                      this._value = child.value;
                    }
                    return child;
                  }
                  setAttribute(k, v) { this._attrs.set(k, String(v)); }
                  getAttribute(k) { return this._attrs.get(k) ?? null; }
                  addEventListener(type, fn) {
                    if (!this._listeners.has(type)) this._listeners.set(type, []);
                    this._listeners.get(type).push(fn);
                  }
                  async dispatchAsync(type) {
                    const list = this._listeners.get(type) || [];
                    const ev = { type, preventDefault() {} };
                    for (const fn of list) {
                      await fn(ev);
                    }
                  }
                }

                const elements = new Map();
                function reg(tag, id, init) {
                  const el = new MockElement(tag, id);
                  if (init) init(el);
                  elements.set(id, el);
                  return el;
                }

                const guildSelect = reg('select', 'guild-select', el => {
                  const o0 = new MockElement('option'); o0.value = ''; el.appendChild(o0);
                  const oA = new MockElement('option'); oA.value = '1001'; oA.setAttribute('data-guild-name', 'Alpha Server'); el.appendChild(oA);
                  const oC = new MockElement('option'); oC.value = '3003'; oC.setAttribute('data-guild-name', 'FirstTime Server'); el.appendChild(oC);
                  el.value = '';
                });
                const panel = reg('section', 'guild-settings-panel', el => { el.className = 'card hidden'; });
                const panelTitle = reg('h2', 'panel-guild-title');
                const statusBadge = reg('span', 'apply-status-badge');
                const versionLabel = reg('span', 'apply-version-label');
                const uiAlert = reg('div', 'ui-alert', el => { el.className = 'alert hidden'; });
                const failureBox = reg('div', 'failure-box', el => { el.className = 'alert alert-error hidden'; });
                const appliedSummaryText = reg('span', 'applied-summary-text');
                const enabledTrue = reg('input', 'enabled-true', el => { el.checked = true; });
                const enabledFalse = reg('input', 'enabled-false', el => { el.checked = false; });
                const welcomeFields = reg('div', 'welcome-fields');
                const channelSelect = reg('select', 'channel-select');
                const messageInput = reg('textarea', 'welcome-message');
                const form = reg('form', 'welcome-form');
                const saveBtn = reg('button', 'save-welcome-btn', el => { el.disabled = true; });
                const reloadBtn = reg('button', 'reload-guild-btn');

                const csrfMeta = new MockElement('meta');
                csrfMeta.setAttribute('content', csrfTokenValue);

                globalThis.document = {
                  getElementById(id) { return elements.get(id) ?? null; },
                  querySelector(sel) { return sel === 'meta[name="csrf-token"]' ? csrfMeta : null; },
                  createElement(tag) { return new MockElement(tag); }
                };

                const realSetInterval = globalThis.setInterval;
                globalThis.setInterval = (fn, ms) => {
                  const t = realSetInterval(fn, ms);
                  if (t && typeof t.unref === 'function') t.unref();
                  return t;
                };

                let forceRaw500 = false;
                const putCalls = [];
                const realFetch = globalThis.fetch;
                globalThis.fetch = async function (input, init = {}) {
                  const relUrl = String(input);
                  const method = (init.method || 'GET').toUpperCase();
                  if (method === 'PUT') {
                    putCalls.push({ url: relUrl, body: JSON.parse(init.body) });
                  }
                  if (forceRaw500 && method === 'GET') {
                    return {
                      ok: false,
                      status: 500,
                      async json() { throw new SyntaxError('Unexpected token < in JSON'); }
                    };
                  }
                  const headers = Object.assign({}, init.headers || {}, {
                    'X-Test-User-Id': 'admin-1',
                    'Cookie': cookieHeader
                  });
                  return await realFetch(baseUrl + relUrl, {
                    method,
                    headers,
                    body: init.body,
                    signal: init.signal
                  });
                };

                {{portalScript}}

                async function flush() {
                  for (let i = 0; i < 12; i++) {
                    await new Promise(r => setTimeout(r, 5));
                  }
                }
                function assert(cond, msg) {
                  if (!cond) {
                    console.error('RECOVERY_UI_FAIL: ' + msg);
                    process.exit(1);
                  }
                }

                // Step A: Select Guild 1001 while backend persistence dependency fails (503)
                guildSelect.value = '1001';
                await guildSelect.dispatchAsync('change');
                await flush();

                assert(!panelTitle.textContent.includes('載入'), `Title must exit loading state on 503, got: ${panelTitle.textContent}`);
                assert(panelTitle.textContent.includes('Alpha Server (1001)'), `Title should identify Alpha Server, got: ${panelTitle.textContent}`);
                assert(statusBadge.textContent === '讀取失敗', `Status badge must show 讀取失敗, got: ${statusBadge.textContent}`);
                assert(appliedSummaryText.textContent === '無法確認（讀取失敗）', `Applied summary must show 無法確認, got: ${appliedSummaryText.textContent}`);
                assert(uiAlert.textContent.includes('暫時無法讀取設定'), `Alert must show 暫時無法讀取設定, got: ${uiAlert.textContent}`);
                assert(saveBtn.disabled === true, 'Save button must remain disabled on read failure');
                assert(reloadBtn.disabled === false, 'Reload button must be enabled on read failure');
                await form.dispatchAsync('submit');
                assert(putCalls.length === 0, 'Save submit during read-failure state must be blocked');

                // Step B: Also verify raw non-JSON HTTP 500 gateway error exits loading state cleanly
                forceRaw500 = true;
                await reloadBtn.dispatchAsync('click');
                await flush();
                assert(!panelTitle.textContent.includes('載入'), `Title must exit loading state on raw 500, got: ${panelTitle.textContent}`);
                assert(statusBadge.textContent === '讀取失敗', `Status badge on raw 500: ${statusBadge.textContent}`);
                assert(appliedSummaryText.textContent === '無法確認（讀取失敗）', `Applied summary on raw 500: ${appliedSummaryText.textContent}`);
                assert(saveBtn.disabled === true, 'Save disabled on raw 500');
                forceRaw500 = false;

                console.log('PHASE_FAILURE_VERIFIED');
                process.exit(0);
                """;

            var psi1 = new ProcessStartInfo("node", "--input-type=module -")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using (var node1 = Process.Start(psi1)!)
            {
                await node1.StandardInput.WriteAsync(nodeScript);
                node1.StandardInput.Close();
                var out1 = await node1.StandardOutput.ReadToEndAsync();
                var err1 = await node1.StandardError.ReadToEndAsync();
                await node1.WaitForExitAsync();
                Assert(node1.ExitCode == 0 && out1.Contains("PHASE_FAILURE_VERIFIED", StringComparison.Ordinal),
                    $"Frontend failure-state test failed (exit={node1.ExitCode}): {err1} {out1}");
            }

            // 6. Now restore Supabase dependency and verify BOTH existing guild reload AND first-time empty guild save + Bot ACK!
            fakePostgRest.SimulateRecovered = true;

            var nodeRecoveryScript = $$"""
                const baseUrl = {{JsonSerializer.Serialize(baseUrl.TrimEnd('/'))}};
                const csrfTokenValue = {{JsonSerializer.Serialize(csrfToken)}};
                const cookieHeader = {{JsonSerializer.Serialize(cookieHeader)}};
                const sharedSecret = {{JsonSerializer.Serialize(sharedSecret)}};

                class MockElement {
                  constructor(tagName, id = '') {
                    this.tagName = tagName.toUpperCase();
                    this.id = id;
                    this.className = '';
                    this.textContent = '';
                    this._innerHTML = '';
                    this._value = '';
                    this.disabled = false;
                    this.checked = false;
                    this.style = {};
                    this.children = [];
                    this._attrs = new Map();
                    this._listeners = new Map();
                    this.classList = {
                      add: (...cls) => {
                        const set = new Set(this.className.split(/\s+/).filter(Boolean));
                        for (const c of cls) set.add(c);
                        this.className = [...set].join(' ');
                      },
                      remove: (...cls) => {
                        const set = new Set(this.className.split(/\s+/).filter(Boolean));
                        for (const c of cls) set.delete(c);
                        this.className = [...set].join(' ');
                      },
                      contains: (c) => this.className.split(/\s+/).filter(Boolean).includes(c)
                    };
                  }
                  get innerHTML() { return this._innerHTML; }
                  set innerHTML(v) {
                    this._innerHTML = String(v);
                    if (v === '') {
                      this.children = [];
                      if (this.tagName === 'SELECT') this._value = '';
                    }
                  }
                  get value() { return this._value; }
                  set value(v) { this._value = String(v ?? ''); }
                  appendChild(child) {
                    this.children.push(child);
                    if (this.tagName === 'SELECT' && this.children.length === 1 && this._value === '') {
                      this._value = child.value;
                    }
                    return child;
                  }
                  setAttribute(k, v) { this._attrs.set(k, String(v)); }
                  getAttribute(k) { return this._attrs.get(k) ?? null; }
                  addEventListener(type, fn) {
                    if (!this._listeners.has(type)) this._listeners.set(type, []);
                    this._listeners.get(type).push(fn);
                  }
                  async dispatchAsync(type) {
                    const list = this._listeners.get(type) || [];
                    const ev = { type, preventDefault() {} };
                    for (const fn of list) {
                      await fn(ev);
                    }
                  }
                }

                const elements = new Map();
                function reg(tag, id, init) {
                  const el = new MockElement(tag, id);
                  if (init) init(el);
                  elements.set(id, el);
                  return el;
                }

                const guildSelect = reg('select', 'guild-select', el => {
                  const o0 = new MockElement('option'); o0.value = ''; el.appendChild(o0);
                  const oA = new MockElement('option'); oA.value = '1001'; oA.setAttribute('data-guild-name', 'Alpha Server'); el.appendChild(oA);
                  const oC = new MockElement('option'); oC.value = '3003'; oC.setAttribute('data-guild-name', 'FirstTime Server'); el.appendChild(oC);
                  el.value = '';
                });
                const panel = reg('section', 'guild-settings-panel', el => { el.className = 'card hidden'; });
                const panelTitle = reg('h2', 'panel-guild-title');
                const statusBadge = reg('span', 'apply-status-badge');
                const versionLabel = reg('span', 'apply-version-label');
                const uiAlert = reg('div', 'ui-alert', el => { el.className = 'alert hidden'; });
                const failureBox = reg('div', 'failure-box', el => { el.className = 'alert alert-error hidden'; });
                const appliedSummaryText = reg('span', 'applied-summary-text');
                const enabledTrue = reg('input', 'enabled-true', el => { el.checked = true; });
                const enabledFalse = reg('input', 'enabled-false', el => { el.checked = false; });
                const welcomeFields = reg('div', 'welcome-fields');
                const channelSelect = reg('select', 'channel-select');
                const messageInput = reg('textarea', 'welcome-message');
                const form = reg('form', 'welcome-form');
                const saveBtn = reg('button', 'save-welcome-btn', el => { el.disabled = true; });
                const reloadBtn = reg('button', 'reload-guild-btn');

                const csrfMeta = new MockElement('meta');
                csrfMeta.setAttribute('content', csrfTokenValue);

                globalThis.document = {
                  getElementById(id) { return elements.get(id) ?? null; },
                  querySelector(sel) { return sel === 'meta[name="csrf-token"]' ? csrfMeta : null; },
                  createElement(tag) { return new MockElement(tag); }
                };

                const realSetInterval = globalThis.setInterval;
                globalThis.setInterval = (fn, ms) => {
                  const t = realSetInterval(fn, ms);
                  if (t && typeof t.unref === 'function') t.unref();
                  return t;
                };

                let failNextGetOnce = true;
                const realFetch = globalThis.fetch;
                globalThis.fetch = async function (input, init = {}) {
                  const relUrl = String(input);
                  const method = (init.method || 'GET').toUpperCase();
                  if (failNextGetOnce && method === 'GET') {
                    failNextGetOnce = false;
                    return {
                      ok: false,
                      status: 503,
                      async json() { return { error: '暫時無法讀取設定', traceId: 'trace-123' }; }
                    };
                  }
                  const headers = Object.assign({}, init.headers || {}, {
                    'X-Test-User-Id': 'admin-1',
                    'Cookie': cookieHeader
                  });
                  return await realFetch(baseUrl + relUrl, {
                    method,
                    headers,
                    body: init.body,
                    signal: init.signal
                  });
                };

                {{portalScript}}

                async function flush() {
                  for (let i = 0; i < 12; i++) {
                    await new Promise(r => setTimeout(r, 5));
                  }
                }
                function assert(cond, msg) {
                  if (!cond) {
                    console.error('RECOVERY_FLOW_FAIL: ' + msg);
                    process.exit(1);
                  }
                }

                // 1) Initial read fails -> click Reload after recovery -> loads existing Guild 1001 cleanly!
                guildSelect.value = '1001';
                await guildSelect.dispatchAsync('change');
                await flush();
                assert(saveBtn.disabled === true && appliedSummaryText.textContent === '無法確認（讀取失敗）', 'Initial failure state active');

                await reloadBtn.dispatchAsync('click');
                await flush();
                assert(saveBtn.disabled === false, 'Save button enabled after dependency recovery + Reload');
                assert(statusBadge.textContent === '已套用', `Expected 已套用 on Guild 1001, got ${statusBadge.textContent}`);
                assert(messageInput.value === 'Existing Alpha {user}!', `Expected existing message, got ${messageInput.value}`);

                // 2) Switch to First-Time Empty Guild 3003 -> displays configurable empty state, saves, Bot ACKs -> shows 已套用!
                guildSelect.value = '3003';
                await guildSelect.dispatchAsync('change');
                await flush();
                assert(statusBadge.textContent === '尚未設定', `Expected 尚未設定 on empty Guild 3003, got ${statusBadge.textContent}`);
                assert(appliedSummaryText.textContent.includes('尚未設定'), `Expected empty summary on Guild 3003, got ${appliedSummaryText.textContent}`);
                assert(saveBtn.disabled === false, 'First-time empty guild must allow editing and saving');

                channelSelect.value = '3301';
                messageInput.value = 'First-time {user} at {server}!';
                await form.dispatchAsync('submit');
                await flush();
                assert(statusBadge.textContent === '等待套用', `Expected 等待套用 after save, got ${statusBadge.textContent}`);

                // Simulate Bot ACKing v1 on Guild 3003, then reload to confirm active state reflects v1!
                const ackRes = await realFetch(baseUrl + '/internal/bot/ack', {
                  method: 'POST',
                  headers: {
                    'Content-Type': 'application/json',
                    'X-Bot-Shared-Secret': sharedSecret
                  },
                  body: JSON.stringify({ guildId: '3003', version: 1, success: true })
                });
                assert(ackRes.status === 200, 'Bot ACK for Guild 3003 v1 succeeded');

                await reloadBtn.dispatchAsync('click');
                await flush();
                assert(statusBadge.textContent === '已套用', `Expected 已套用 after Bot ACK, got ${statusBadge.textContent}`);
                assert(appliedSummaryText.textContent.includes('First-time {user} at {server}!'), `Applied summary must display newly active message, got ${appliedSummaryText.textContent}`);

                console.log('PHASE_RECOVERY_AND_EMPTY_VERIFIED');
                process.exit(0);
                """;

            var psi2 = new ProcessStartInfo("node", "--input-type=module -")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using (var node2 = Process.Start(psi2)!)
            {
                await node2.StandardInput.WriteAsync(nodeRecoveryScript);
                node2.StandardInput.Close();
                var out2 = await node2.StandardOutput.ReadToEndAsync();
                var err2 = await node2.StandardError.ReadToEndAsync();
                await node2.WaitForExitAsync();
                Assert(node2.ExitCode == 0 && out2.Contains("PHASE_RECOVERY_AND_EMPTY_VERIFIED", StringComparison.Ordinal),
                    $"Frontend recovery & empty-state test failed (exit={node2.ExitCode}): {err2} {out2}");
            }
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    private sealed class CollectingLoggerProvider : ILoggerProvider
    {
        private readonly object _lock = new();
        private readonly List<string> _entries = [];

        public IReadOnlyList<string> Entries
        {
            get
            {
                lock (_lock)
                {
                    return _entries.ToList();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new EntryLogger(categoryName, this);

        public void Dispose() { }

        private void Add(string line)
        {
            lock (_lock)
            {
                _entries.Add(line);
            }
        }

        private sealed class EntryLogger(string category, CollectingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                var msg = formatter(state, exception);
                var exPart = exception is null ? string.Empty : $" | EX: {exception}";
                owner.Add($"[{logLevel}] {category}: {msg}{exPart}");
            }
        }
    }

    private async Task TestErpLayoutWorkspacesAndInteractionsAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        await SeedTwoGuildsAsync(h);
        // Add third unconfigured guild (empty state) managed by adminA
        h.Perms.InstalledGuilds["3003"] = ("Gamma Empty", [new GuildChannelInfo { Id = "3301", Name = "gamma-ch", CanSendWelcomeMessage = true }]);
        using (var sync3 = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync"))
        {
            sync3.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            sync3.Content = JsonContent.Create(new BotSyncRequest
            {
                IsConnected = true,
                BotTag = "SuDo_bot#0001",
                Guilds =
                [
                    new BotGuildSnapshot { Id = "1001", Name = "Alpha Server", MemberCount = 42, Channels = h.Perms.InstalledGuilds["1001"].Channels },
                    new BotGuildSnapshot { Id = "2002", Name = "Beta Server", MemberCount = 18, Channels = h.Perms.InstalledGuilds["2002"].Channels },
                    new BotGuildSnapshot { Id = "3003", Name = "Gamma Empty", MemberCount = 7, Channels = h.Perms.InstalledGuilds["3003"].Channels, ActiveWelcome = null }
                ]
            });
            Assert((await h.Client.SendAsync(sync3)).StatusCode == HttpStatusCode.OK, "Seed 3 guilds including empty guild 3003");
        }

        const string ownerOnlyUser = "900000000000000001";
        const string serverOnlyAdmin = "810000000000000001";
        const string regularUser = "820000000000000001";
        h.Perms.UserManagedGuilds[serverOnlyAdmin] = ["1001", "3003"];

        // 1. Verify all 4 role navigation views & HTML structure:
        //    (a) Owner-only: owner sidebar ("總覽", "伺服器清單", "套用失敗紀錄"), NO mode switcher, light/dark workspace + focus styles + mobile drawer
        using (var rOwner = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            rOwner.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerOnlyUser);
            var resp = await h.Client.SendAsync(rOwner);
            var html = await resp.Content.ReadAsStringAsync();
            Assert(resp.StatusCode == HttpStatusCode.OK, "Owner-only ERP page renders 200");
            Assert(html.Contains("Bot 擁有者（唯讀）", StringComparison.Ordinal), "Owner badge shown");
            Assert(html.Contains("nav-owner-overview", StringComparison.Ordinal) && html.Contains("nav-owner-guilds", StringComparison.Ordinal) && html.Contains("nav-owner-failures", StringComparison.Ordinal), "Owner sidebar links present");
            Assert(!html.Contains("<nav class=\"mode-tabs\"", StringComparison.Ordinal), "Owner-only user must NOT see mode switch tabs");
            Assert(html.Contains("sidebar-toggle-btn", StringComparison.Ordinal) && html.Contains("@media (max-width: 860px)", StringComparison.Ordinal), "Responsive mobile nav toggle included");
            Assert(html.Contains(":focus-visible", StringComparison.Ordinal) && html.Contains("theme-toggle-btn", StringComparison.Ordinal), "Accessible keyboard focus ring and topbar theme toggle included");
            Assert(html.Contains("--bg: #FFF6E8;", StringComparison.Ordinal) && html.Contains("--text: #3D2B32;", StringComparison.Ordinal) && html.Contains("--peach: #F58B68;", StringComparison.Ordinal) && html.Contains("--primary: #A9432C;", StringComparison.Ordinal), "Owner workspace uses guinea pig light brand color palette");
            Assert(html.Contains("html[data-theme=\"dark\"]", StringComparison.Ordinal) && html.Contains("--bg: #20191D;", StringComparison.Ordinal) && html.Contains("--surface: #30252C;", StringComparison.Ordinal) && html.Contains("--text: #FFF1E5;", StringComparison.Ordinal), "Owner workspace includes dark theme palette");
            Assert(html.Contains("owner-overview-grid", StringComparison.Ordinal) && html.Contains("owner-primary-card", StringComparison.Ordinal) && html.Contains("owner-secondary-card", StringComparison.Ordinal), "Owner overview highlights connection status & heartbeat as primary summary and guild count as secondary");
            Assert(html.Contains("erp-card-table", StringComparison.Ordinal) && html.Contains("num-col", StringComparison.Ordinal), "Owner tables use compact scannable alignment");
            Assert(html.Contains(">SU<", StringComparison.Ordinal) && !html.Contains(">SD<", StringComparison.Ordinal) && !html.Contains("Su 幫你 Do", StringComparison.Ordinal), "Owner sidebar brand mark keeps SU abbreviation and removes Su 幫你 Do tagline");
            Assert(!html.Contains("測試公會", StringComparison.Ordinal) && !html.Contains("預覽帳號", StringComparison.Ordinal), "Owner UI contains no hardcoded test guild or preview account copy");
        }

        //    (b) Server-only admin: server sidebar ("總覽", "歡迎設定"), global server selector, NO mode switcher, denied owner route (403)
        string serverHtml;
        string serverCsrf;
        using (var rAdmin = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            rAdmin.Headers.Add(TestHeaderAuthHandler.UserIdHeader, serverOnlyAdmin);
            var resp = await h.Client.SendAsync(rAdmin);
            serverHtml = await resp.Content.ReadAsStringAsync();
            Assert(resp.StatusCode == HttpStatusCode.OK, "Server admin ERP page renders 200");
            Assert(serverHtml.Contains("伺服器管理者", StringComparison.Ordinal), "Server admin badge shown");
            Assert(serverHtml.Contains("nav-server-overview", StringComparison.Ordinal) && serverHtml.Contains("nav-server-welcome", StringComparison.Ordinal), "Server sidebar nav items present");
            Assert(serverHtml.Contains("目前生效", StringComparison.Ordinal) && serverHtml.Contains("設定編輯", StringComparison.Ordinal), "Welcome sections clearly divided");
            Assert(!serverHtml.Contains("<nav class=\"mode-tabs\"", StringComparison.Ordinal), "Server-only admin must NOT see mode switch tabs");
            Assert(!serverHtml.Contains("Beta Server", StringComparison.Ordinal), "Server-only admin must NOT see unmanaged Beta Server");
            var m = Regex.Match(serverHtml, """<meta\s+name="csrf-token"\s+content="([^"]+)"\s*/>""");
            Assert(m.Success, "CSRF meta token present in server HTML");
            serverCsrf = WebUtility.HtmlDecode(m.Groups[1].Value);
            Assert(serverHtml.Contains("grid-template-columns: minmax(0, 1fr);", StringComparison.Ordinal), "Mobile 390px single-column grid prevents intrinsic min-content overflow");
            Assert(serverHtml.Contains("flex: 1 1 100%;", StringComparison.Ordinal) && serverHtml.Contains("text-overflow: ellipsis;", StringComparison.Ordinal), "Mobile 390px server selector stacks full-width without overflowing");
            Assert(serverHtml.Contains("overflow-wrap: anywhere;", StringComparison.Ordinal), "Card summaries wrap long guild/channel strings within 390px viewport");
            Assert(serverHtml.Contains("visibility: hidden;", StringComparison.Ordinal) && serverHtml.Contains("transform: translateX(-100%);", StringComparison.Ordinal), "Closed mobile sidebar is hidden from focus and viewport");
            Assert(serverHtml.Contains("theme-toggle-btn", StringComparison.Ordinal) && serverHtml.Contains("--bg: #FFF6E8;", StringComparison.Ordinal) && serverHtml.Contains("--text: #3D2B32;", StringComparison.Ordinal) && serverHtml.Contains("--peach: #F58B68;", StringComparison.Ordinal) && serverHtml.Contains("--primary: #A9432C;", StringComparison.Ordinal) && serverHtml.Contains("--bg: #20191D;", StringComparison.Ordinal), "Server admin workspace shares identical guinea pig light/dark brand palette and theme switcher");
            Assert(serverHtml.Contains("welcome-split-grid", StringComparison.Ordinal) && serverHtml.Contains("welcome-main-card", StringComparison.Ordinal) && serverHtml.Contains("welcome-side-card", StringComparison.Ordinal), "Desktop welcome settings uses primary edit column and secondary active-status column");
            Assert(serverHtml.Contains("form-actions-bar", StringComparison.Ordinal) && !serverHtml.Contains("welcome-reload-secondary-btn", StringComparison.Ordinal), "Save and Reload buttons are concentrated in the form action bar without duplicate header reload button");
            Assert(serverHtml.Contains(">SU<", StringComparison.Ordinal) && !serverHtml.Contains(">SD<", StringComparison.Ordinal) && !serverHtml.Contains("Su 幫你 Do", StringComparison.Ordinal), "Server sidebar brand mark keeps SU abbreviation and removes Su 幫你 Do tagline");
            Assert(!serverHtml.Contains("測試公會", StringComparison.Ordinal) && !serverHtml.Contains("預覽帳號", StringComparison.Ordinal), "Server UI contains no hardcoded test guild or preview account copy");
        }

        //    (c) Dual-qualification user (owner + admin of Guild A): CAN switch modes, still blocked from Guild B
        h.Perms.UserManagedGuilds[ownerOnlyUser] = ["1001"];
        using (var rDual = new HttpRequestMessage(HttpMethod.Get, "/?mode=server"))
        {
            rDual.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerOnlyUser);
            var html = await (await h.Client.SendAsync(rDual)).Content.ReadAsStringAsync();
            Assert(html.Contains("mode-tabs", StringComparison.Ordinal) && html.Contains("?mode=owner", StringComparison.Ordinal), "Dual-qualification user sees mode switcher");
        }
        using (var rDualOwner = new HttpRequestMessage(HttpMethod.Get, "/?mode=owner&tab=guilds"))
        {
            rDualOwner.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerOnlyUser);
            var resp = await h.Client.SendAsync(rDualOwner);
            var html = await resp.Content.ReadAsStringAsync();
            Assert(resp.StatusCode == HttpStatusCode.OK && html.Contains("?mode=server", StringComparison.Ordinal), "Dual-qualification user accesses owner tab cleanly");
        }
        h.Perms.UserManagedGuilds.Remove(ownerOnlyUser);

        //    (d) Regular user with no permissions: no-permission page; unauthenticated user: login page with SU brand mark
        using (var rReg = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            rReg.Headers.Add(TestHeaderAuthHandler.UserIdHeader, regularUser);
            var html = await (await h.Client.SendAsync(rReg)).Content.ReadAsStringAsync();
            Assert(html.Contains("無可管理的伺服器或權限不足", StringComparison.Ordinal), "General user gets no-permission page");
        }
        using (var rUnauth = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            var loginHtml = await (await h.Client.SendAsync(rUnauth)).Content.ReadAsStringAsync();
            Assert(loginHtml.Contains(">SU<", StringComparison.Ordinal) && !loginHtml.Contains(">SD<", StringComparison.Ordinal) && !loginHtml.Contains("Su 幫你 Do", StringComparison.Ordinal), "Login page brand mark keeps SU abbreviation and removes Su 幫你 Do tagline");
            Assert(!loginHtml.Contains("測試公會", StringComparison.Ordinal) && !loginHtml.Contains("預覽帳號", StringComparison.Ordinal), "Login UI contains no hardcoded test guild or preview account copy");
        }

        // 2. Fetch Owner HTML after seeding failure record for frontend owner-tab & failure-summary tests
        string ownerHtml;
        using (var rOwner2 = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            rOwner2.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerOnlyUser);
            ownerHtml = await (await h.Client.SendAsync(rOwner2)).Content.ReadAsStringAsync();
        }

        // 3. Execute BOTH Server ERP script AND Owner ERP script in Node:
        //    - Mobile nav toggle, Owner tab switches ("總覽" -> "伺服器清單" -> "套用失敗紀錄"), Owner error fallback showing "無法讀取" (no fake 0)
        //    - Server tab switches, Empty guild (3003), HTTP 500 read failure -> "讀取失敗" / "無法確認" + Reload recovery
        //    - Unsaved changes prompt when switching servers (Cancel retains edits, Confirm discards & loads next server)
        //    - Delayed response from previous guild cannot overwrite new guild, Save -> 等待套用 -> Bot ACK -> 已套用
        var serverScriptMatch = Regex.Match(serverHtml, "<script>([\\s\\S]*?)</script>", RegexOptions.IgnoreCase);
        var ownerScriptMatch = Regex.Match(ownerHtml, "<script>([\\s\\S]*?)</script>", RegexOptions.IgnoreCase);
        Assert(serverScriptMatch.Success && ownerScriptMatch.Success, "Both ERP workspace scripts found");

        var cookieHeader = string.Join(
            "; ",
            ((HttpClientHandler)GetFieldHandler(h)).CookieContainer
                .GetCookies(h.Client.BaseAddress!)
                .Cast<Cookie>()
                .Select(c => $"{c.Name}={c.Value}"));

        var baseUrl = h.Client.BaseAddress!.ToString().TrimEnd('/');
        var nodeScript = $$"""
            const baseUrl = {{JsonSerializer.Serialize(baseUrl)}};
            const csrfTokenValue = {{JsonSerializer.Serialize(serverCsrf)}};
            const cookieHeader = {{JsonSerializer.Serialize(cookieHeader)}};

            function makeMockDom(presetIds) {
              const elements = new Map();
              class MockEl {
                constructor(tag, id = '') {
                  this.tagName = tag.toUpperCase();
                  this.id = id;
                  this.className = '';
                  this.textContent = '';
                  this._innerHTML = '';
                  this._value = '';
                  this.disabled = false;
                  this.checked = false;
                  this.focused = false;
                  this.style = {};
                  this.children = [];
                  this._attrs = new Map();
                  this._listeners = new Map();
                  this.classList = {
                    add: (...cls) => {
                      const s = new Set(this.className.split(/\s+/).filter(Boolean));
                      cls.forEach(c => s.add(c));
                      this.className = [...s].join(' ');
                    },
                    remove: (...cls) => {
                      const s = new Set(this.className.split(/\s+/).filter(Boolean));
                      cls.forEach(c => s.delete(c));
                      this.className = [...s].join(' ');
                    },
                    toggle: (c, force) => {
                      const s = new Set(this.className.split(/\s+/).filter(Boolean));
                      const want = force === undefined ? !s.has(c) : Boolean(force);
                      if (want) s.add(c); else s.delete(c);
                      this.className = [...s].join(' ');
                      return want;
                    },
                    contains: (c) => this.className.split(/\s+/).filter(Boolean).includes(c)
                  };
                }
                get innerHTML() { return this._innerHTML; }
                set innerHTML(v) {
                  this._innerHTML = String(v);
                  if (v === '') {
                    this.children = [];
                    if (this.tagName === 'SELECT') this._value = '';
                  }
                }
                get value() { return this._value; }
                set value(v) { this._value = String(v ?? ''); }
                focus() { this.focused = true; }
                appendChild(ch) {
                  this.children.push(ch);
                  if (this.tagName === 'SELECT' && this.children.length === 1 && this._value === '') this._value = ch.value;
                  return ch;
                }
                setAttribute(k, v) { this._attrs.set(k, String(v)); }
                getAttribute(k) { return this._attrs.get(k) ?? null; }
                removeAttribute(k) { this._attrs.delete(k); }
                addEventListener(type, fn) {
                  if (!this._listeners.has(type)) this._listeners.set(type, []);
                  this._listeners.get(type).push(fn);
                }
                async dispatchAsync(type, extra = {}) {
                  const list = this._listeners.get(type) || [];
                  const ev = Object.assign({ type, preventDefault() {} }, extra);
                  for (const fn of list) await fn(ev);
                }
              }

              for (const [id, tag, init] of presetIds) {
                const el = new MockEl(tag, id);
                if (init) init(el, MockEl);
                elements.set(id, el);
              }
              const csrfMeta = new MockEl('meta');
              csrfMeta.setAttribute('content', csrfTokenValue);
              const htmlRoot = new MockEl('html');
              htmlRoot.setAttribute('data-theme', 'light');

              globalThis.document = {
                documentElement: htmlRoot,
                getElementById: (id) => elements.get(id) ?? null,
                querySelector: (sel) => sel === 'meta[name="csrf-token"]' ? csrfMeta : null,
                querySelectorAll: (sel) => sel === '[data-owner-jump]'
                  ? [...elements.values()].filter(e => e.getAttribute('data-owner-jump') !== null)
                  : [],
                createElement: (tag) => new MockEl(tag),
                createTextNode: (t) => new MockEl('#text')
              };
              return elements;
            }

            // Shared in-memory localStorage + controllable OS prefers-color-scheme mock
            const storageMap = new Map();
            globalThis.localStorage = {
              getItem: (k) => storageMap.has(k) ? storageMap.get(k) : null,
              setItem: (k, v) => storageMap.set(k, String(v)),
              removeItem: (k) => storageMap.delete(k)
            };
            let osPrefersDark = true;
            globalThis.matchMedia = (q) => ({
              matches: q === '(prefers-color-scheme: dark)' ? osPrefersDark : false,
              addEventListener() {}
            });

            const realSetInterval = globalThis.setInterval;
            globalThis.setInterval = (fn, ms) => {
              const t = realSetInterval(fn, ms);
              if (t && typeof t.unref === 'function') t.unref();
              return t;
            };
            function assert(cond, msg) {
              if (!cond) {
                console.error('ERP_TEST_FAIL: ' + msg);
                process.exit(1);
              }
            }
            async function flush() {
              for (let i = 0; i < 12; i++) await new Promise(r => setTimeout(r, 5));
            }

            // --- Part 1: Owner Workspace JS ---
            const ownerEls = makeMockDom([
              ['erp-sidebar', 'aside'],
              ['sidebar-backdrop', 'div', el => { el.className = 'sidebar-backdrop hidden'; }],
              ['sidebar-toggle-btn', 'button', el => { el.setAttribute('aria-expanded', 'false'); }],
              ['theme-toggle-btn', 'button', el => { el.setAttribute('aria-pressed', 'false'); }],
              ['theme-toggle-icon', 'span'],
              ['theme-toggle-label', 'span'],
              ['owner-conn-banner', 'div'],
              ['owner-banner-text', 'span'],
              ['owner-tab-overview', 'section', el => { el.className = 'erp-view'; }],
              ['owner-tab-guilds', 'section', el => { el.className = 'erp-card erp-view hidden'; }],
              ['owner-tab-failures', 'section', el => { el.className = 'erp-card erp-view hidden'; }],
              ['nav-owner-overview', 'a', el => { el.className = 'nav-item active'; el.setAttribute('aria-current', 'page'); }],
              ['nav-owner-guilds', 'a', el => { el.className = 'nav-item'; }],
              ['nav-owner-failures', 'a', el => { el.className = 'nav-item'; }],
              ['owner-page-title', 'h1'],
              ['owner-breadcrumb-current', 'span'],
              ['owner-alert', 'div', el => { el.className = 'alert hidden'; }],
              ['refresh-owner-btn', 'button'],
              ['owner-conn-status', 'span'],
              ['owner-bot-tag', 'div'],
              ['owner-last-heartbeat', 'div'],
              ['owner-guild-count', 'div'],
              ['owner-guilds-tbody', 'tbody'],
              ['owner-failures-tbody', 'tbody'],
              ['jump-failures', 'button', el => { el.setAttribute('data-owner-jump', 'failures'); }]
            ]);

            let ownerApi500 = false;
            const realFetch = globalThis.fetch;
            globalThis.fetch = async function (input, init = {}) {
              if (ownerApi500) return { ok: false, status: 500, async json() { return {}; } };
              const headers = Object.assign({}, init.headers || {}, { 'X-Test-User-Id': {{JsonSerializer.Serialize(ownerOnlyUser)}} });
              return await realFetch(baseUrl + String(input), { method: init.method || 'GET', headers });
            };

            (function () {
              {{ownerScriptMatch.Groups[1].Value}}
            })();

            // First visit with no stored preference follows OS prefers-color-scheme: dark
            assert(document.documentElement.getAttribute('data-theme') === 'dark', 'First visit with OS dark preference defaults to dark');
            assert(ownerEls.get('theme-toggle-btn').getAttribute('aria-pressed') === 'true', 'Dark theme sets aria-pressed=true');
            assert(ownerEls.get('theme-toggle-label').textContent === '深色', 'Dark theme shows 深色 label');

            // Manual toggle to light -> updates DOM and persists to localStorage
            await ownerEls.get('theme-toggle-btn').dispatchAsync('click');
            assert(document.documentElement.getAttribute('data-theme') === 'light', 'Manual toggle switches to light');
            assert(localStorage.getItem('sudobot-portal-theme') === 'light', 'Manual light preference saved in localStorage');
            // Toggle back to dark -> persists 'dark', and flip OS preference to light to prove stored preference wins on reload / role switch!
            await ownerEls.get('theme-toggle-btn').dispatchAsync('click');
            assert(localStorage.getItem('sudobot-portal-theme') === 'dark', 'Manual dark preference saved in localStorage');
            osPrefersDark = false;

            // Toggle mobile nav drawer
            await ownerEls.get('sidebar-toggle-btn').dispatchAsync('click');
            assert(ownerEls.get('erp-sidebar').classList.contains('open'), 'Mobile sidebar opens on toggle click');
            assert(ownerEls.get('sidebar-toggle-btn').getAttribute('aria-expanded') === 'true', 'aria-expanded updates on open');

            // Navigate sidebar: 總覽 -> 伺服器清單 -> 套用失敗紀錄
            await ownerEls.get('nav-owner-guilds').dispatchAsync('click');
            assert(!ownerEls.get('owner-tab-guilds').classList.contains('hidden'), 'Guilds tab visible after click');
            assert(ownerEls.get('nav-owner-guilds').getAttribute('aria-current') === 'page', 'Active nav marks aria-current=page');
            assert(!ownerEls.get('erp-sidebar').classList.contains('open'), 'Mobile sidebar closes after navigation');

            await ownerEls.get('jump-failures').dispatchAsync('click');
            assert(!ownerEls.get('owner-tab-failures').classList.contains('hidden'), 'Failures tab visible via jump button');

            // Refresh owner success -> shows 3 guilds
            await ownerEls.get('refresh-owner-btn').dispatchAsync('click');
            await flush();
            assert(ownerEls.get('owner-guild-count').textContent === '3', `Owner guild count expected 3, got ${ownerEls.get('owner-guild-count').textContent}`);

            // Refresh owner HTTP 500 -> shows 無法讀取 & 未知, never fake 0
            ownerApi500 = true;
            await ownerEls.get('refresh-owner-btn').dispatchAsync('click');
            await flush();
            assert(ownerEls.get('owner-guild-count').textContent === '無法讀取', 'Failed owner refresh must display 無法讀取');
            assert(ownerEls.get('owner-conn-status').textContent === '未知', 'Failed owner refresh sets status 未知');
            ownerApi500 = false;

            // --- Part 2: Server Admin Workspace JS ---
            const sEls = makeMockDom([
              ['erp-sidebar', 'aside'],
              ['sidebar-backdrop', 'div', el => { el.className = 'sidebar-backdrop hidden'; }],
              ['sidebar-toggle-btn', 'button', el => { el.setAttribute('aria-expanded', 'false'); }],
              ['theme-toggle-btn', 'button', el => { el.setAttribute('aria-pressed', 'false'); }],
              ['theme-toggle-icon', 'span'],
              ['theme-toggle-label', 'span'],
              ['server-conn-banner', 'div'],
              ['server-conn-text', 'span'],
              ['guild-select', 'select', (el, MockEl) => {
                const o0 = new MockEl('option'); o0.value = ''; el.appendChild(o0);
                const o1 = new MockEl('option'); o1.value = '1001'; o1.setAttribute('data-guild-name', 'Alpha Server'); el.appendChild(o1);
                const o3 = new MockEl('option'); o3.value = '3003'; o3.setAttribute('data-guild-name', 'Gamma Empty'); el.appendChild(o3);
              }],
              ['topbar-active-guild', 'span'],
              ['sidebar-guild-indicator', 'div'],
              ['server-breadcrumb-current', 'span'],
              ['summary-guild-name', 'div'],
              ['summary-guild-id', 'div'],
              ['summary-next-step', 'div'],
              ['unsaved-indicator', 'span', el => { el.className = 'badge badge-warn hidden'; }],
              ['server-empty-guide', 'section', el => { el.className = 'erp-card'; }],
              ['guild-settings-panel', 'section', el => { el.className = 'hidden'; }],
              ['panel-guild-title', 'h1'],
              ['apply-status-badge', 'span'],
              ['apply-version-label', 'dd'],
              ['applied-version-val', 'dd'],
              ['applied-channel-val', 'dd'],
              ['ui-alert', 'div', el => { el.className = 'alert hidden'; }],
              ['failure-box', 'div', el => { el.className = 'alert alert-error hidden'; }],
              ['overview-applied-text', 'p'],
              ['overview-latest-text', 'p'],
              ['applied-summary-text', 'span'],
              ['enabled-true', 'input', el => { el.checked = true; }],
              ['enabled-false', 'input', el => { el.checked = false; }],
              ['welcome-fields', 'div'],
              ['channel-select', 'select'],
              ['welcome-message', 'textarea'],
              ['msg-char-count', 'span'],
              ['welcome-form', 'form'],
              ['save-welcome-btn', 'button', el => { el.disabled = true; }],
              ['reload-guild-btn', 'button', el => { el.disabled = true; }],
              ['overview-reload-btn', 'button', el => { el.disabled = true; }],
              ['goto-welcome-btn', 'button'],
              ['nav-server-overview', 'a', el => { el.className = 'nav-item active'; el.setAttribute('aria-current', 'page'); }],
              ['nav-server-welcome', 'a', el => { el.className = 'nav-item'; }],
              ['server-tab-overview', 'div', el => { el.className = 'erp-view'; }],
              ['server-tab-welcome', 'div', el => { el.className = 'erp-view hidden'; }],
              ['unsaved-confirm-modal', 'div', el => { el.className = 'modal-backdrop hidden'; }],
              ['cancel-switch-btn', 'button'],
              ['confirm-switch-btn', 'button']
            ]);

            let simulateServer500 = true;
            globalThis.fetch = async function (input, init = {}) {
              const relUrl = String(input);
              const method = (init.method || 'GET').toUpperCase();
              if (simulateServer500 && method === 'GET') {
                return { ok: false, status: 500, async json() { throw new SyntaxError('HTTP 500'); } };
              }
              const headers = Object.assign({}, init.headers || {}, {
                'X-Test-User-Id': {{JsonSerializer.Serialize(serverOnlyAdmin)}},
                'Cookie': cookieHeader
              });
              return await realFetch(baseUrl + relUrl, { method, headers, body: init.body, signal: init.signal });
            };

            (function () {
              {{serverScriptMatch.Groups[1].Value}}
            })();

            // Stored 'dark' preference must persist across reload & role switch (Owner -> Server Admin), overriding OS light!
            assert(document.documentElement.getAttribute('data-theme') === 'dark', 'Stored dark preference persists across reload and role switch');
            assert(sEls.get('theme-toggle-label').textContent === '深色', 'Server workspace initializes with stored 深色 label');

            // Step A: Select Guild 1001 during HTTP 500 -> shows 讀取失敗 + 無法確認 + Save disabled
            sEls.get('guild-select').value = '1001';
            await sEls.get('guild-select').dispatchAsync('change');
            await flush();
            assert(sEls.get('apply-status-badge').textContent === '讀取失敗', 'HTTP 500 displays 讀取失敗');
            assert(sEls.get('overview-applied-text').textContent === '無法讀取', 'HTTP 500 overview shows 無法讀取');
            assert(sEls.get('save-welcome-btn').disabled === true, 'Save disabled after HTTP 500');

            // Step B: Reload after recovery -> loads Guild 1001, navigate to 歡迎設定 tab
            simulateServer500 = false;
            await sEls.get('reload-guild-btn').dispatchAsync('click');
            await flush();
            assert(sEls.get('apply-status-badge').textContent === '已套用', 'Reload restores Guild 1001 已套用 state');
            await sEls.get('goto-welcome-btn').dispatchAsync('click');
            assert(!sEls.get('server-tab-welcome').classList.contains('hidden'), 'Welcome tab opens via CTA button');
            assert(sEls.get('nav-server-welcome').getAttribute('aria-current') === 'page', 'Welcome nav marks aria-current=page');

            // Step C: Edit welcome message (unsaved) -> toggle theme mid-edit -> must preserve ALL inputs, tab, server, and dirty state!
            sEls.get('channel-select').value = '1102';
            await sEls.get('channel-select').dispatchAsync('change');
            sEls.get('welcome-message').value = 'Unsaved edit on 1001';
            await sEls.get('welcome-message').dispatchAsync('input');
            assert(!sEls.get('unsaved-indicator').classList.contains('hidden'), 'Unsaved indicator visible when dirty');

            await sEls.get('theme-toggle-btn').dispatchAsync('click');
            assert(document.documentElement.getAttribute('data-theme') === 'light', 'Mid-edit theme switch changes to light immediately');
            assert(sEls.get('guild-select').value === '1001', 'Mid-edit theme switch preserves selected guild');
            assert(!sEls.get('server-tab-welcome').classList.contains('hidden'), 'Mid-edit theme switch preserves active welcome tab');
            assert(sEls.get('channel-select').value === '1102', 'Mid-edit theme switch preserves selected channel');
            assert(sEls.get('welcome-message').value === 'Unsaved edit on 1001', 'Mid-edit theme switch preserves unsaved textarea input');
            assert(!sEls.get('unsaved-indicator').classList.contains('hidden'), 'Mid-edit theme switch preserves unsaved dirty indicator');

            sEls.get('guild-select').value = '3003';
            await sEls.get('guild-select').dispatchAsync('change');
            assert(!sEls.get('unsaved-confirm-modal').classList.contains('hidden'), 'Unsaved modal must prompt before switching guilds');
            assert(sEls.get('guild-select').value === '1001', 'Guild selector temporarily stays on 1001 while awaiting confirmation');

            // Cancel switch -> keeps 1001 edits
            await sEls.get('cancel-switch-btn').dispatchAsync('click');
            assert(sEls.get('unsaved-confirm-modal').classList.contains('hidden'), 'Modal closes on Cancel');
            assert(sEls.get('welcome-message').value === 'Unsaved edit on 1001', 'Cancelling switch preserves unsaved edits');

            // Try switching again and Confirm -> discards old state and loads Empty Guild 3003!
            sEls.get('guild-select').value = '3003';
            await sEls.get('guild-select').dispatchAsync('change');
            await sEls.get('confirm-switch-btn').dispatchAsync('click');
            await flush();
            assert(sEls.get('guild-select').value === '3003', 'Confirming switch selects Guild 3003');
            assert(sEls.get('apply-status-badge').textContent === '尚未設定', 'Empty Guild 3003 shows 尚未設定');
            assert(sEls.get('applied-summary-text').textContent.includes('無資料'), 'Empty Guild 3003 shows 無資料 summary');

            // Step D: Save Guild 3003 -> backend returns 等待套用 -> Bot ACK -> reload transitions to 已套用!
            sEls.get('channel-select').value = '3301';
            sEls.get('welcome-message').value = 'ERP 歡迎 {user} 來到 {server}！';
            await sEls.get('welcome-form').dispatchAsync('submit');
            await flush();
            assert(sEls.get('apply-status-badge').textContent === '等待套用', 'After save shows 等待套用');

            const ackResp = await realFetch(baseUrl + '/internal/bot/ack', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json', 'X-Bot-Shared-Secret': {{JsonSerializer.Serialize(TestServerHarness.SharedSecret)}} },
              body: JSON.stringify({ guildId: '3003', version: 1, success: true })
            });
            assert(ackResp.status === 200, 'Bot ACK succeeds');
            await sEls.get('reload-guild-btn').dispatchAsync('click');
            await flush();
            assert(sEls.get('apply-status-badge').textContent === '已套用', 'After Bot ACK shows 已套用');
            assert(sEls.get('applied-version-val').textContent === '版本 v1', 'Secondary column displays active applied version v1');
            assert(sEls.get('applied-channel-val').textContent.includes('3301'), 'Secondary column displays active applied channel');

            console.log('ERP_WORKSPACES_OK');
            process.exit(0);
            """;

        var psi = new ProcessStartInfo("node", "--input-type=module -")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        await proc.StandardInput.WriteAsync(nodeScript);
        proc.StandardInput.Close();
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert(proc.ExitCode == 0 && stdout.Contains("ERP_WORKSPACES_OK", StringComparison.Ordinal),
            $"ERP workspace test failed (exit={proc.ExitCode}): {stderr} {stdout}");
    }

    private async Task TestGuildSettingsExpansionLeaveAndMessageLogsAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        await SeedTwoGuildsAsync(h);

        const string ownerOnlyUser = "900000000000000001";
        const string adminA = "810000000000000001";
        const string adminDualGuild = "810000000000000002";
        const string generalUser = "820000000000000001";
        h.Perms.UserManagedGuilds[adminA] = ["1001"];
        h.Perms.UserManagedGuilds[adminDualGuild] = ["1001", "2002"];

        // 1. Verify grouped ERP sidebar structure & tab routing (?tab=message-logs)
        string msgLogPageHtml;
        string csrfA;
        using (var rPage = new HttpRequestMessage(HttpMethod.Get, "/?mode=server&tab=message-logs"))
        {
            rPage.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var resp = await h.Client.SendAsync(rPage);
            msgLogPageHtml = await resp.Content.ReadAsStringAsync();
            Assert(resp.StatusCode == HttpStatusCode.OK, "Server message-logs tab renders 200");
            Assert(msgLogPageHtml.Contains("工作區", StringComparison.Ordinal) &&
                   msgLogPageHtml.Contains("社群設定", StringComparison.Ordinal) &&
                   msgLogPageHtml.Contains("管理工具", StringComparison.Ordinal),
                "Server sidebar renders grouped menu labels");
            Assert(msgLogPageHtml.Contains("歡迎與離開", StringComparison.Ordinal) &&
                   msgLogPageHtml.Contains("訊息紀錄", StringComparison.Ordinal) &&
                   msgLogPageHtml.Contains("nav-server-message-logs", StringComparison.Ordinal),
                "Server sidebar renders 歡迎與離開 and 訊息紀錄 items");
            Assert(!msgLogPageHtml.Contains("反應身分組", StringComparison.Ordinal) &&
                   !msgLogPageHtml.Contains("排程提醒", StringComparison.Ordinal) &&
                   !msgLogPageHtml.Contains("成員管理", StringComparison.Ordinal),
                "Batch 1 must NOT show unimplemented placeholder sidebar items");
            var m = Regex.Match(msgLogPageHtml, """<meta\s+name="csrf-token"\s+content="([^"]+)"\s*/>""");
            Assert(m.Success, "CSRF token present on message-logs HTML");
            csrfA = WebUtility.HtmlDecode(m.Groups[1].Value);
        }

        // 2. Four-role & cross-server authorization checks on /leave and /message-logs
        foreach (var path in new[] { "/api/guilds/1001/leave", "/api/guilds/1001/message-logs" })
        {
            // (a) Unauthenticated -> 401
            Assert((await h.Client.GetAsync(path)).StatusCode == HttpStatusCode.Unauthorized, $"Unauthenticated GET {path} -> 401");

            // (b) General user -> 403
            using var rGen = new HttpRequestMessage(HttpMethod.Get, path);
            rGen.Headers.Add(TestHeaderAuthHandler.UserIdHeader, generalUser);
            Assert((await h.Client.SendAsync(rGen)).StatusCode == HttpStatusCode.Forbidden, $"General user GET {path} -> 403");

            // (c) Bot Owner without guild admin -> 403
            using var rOwn = new HttpRequestMessage(HttpMethod.Get, path);
            rOwn.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerOnlyUser);
            Assert((await h.Client.SendAsync(rOwn)).StatusCode == HttpStatusCode.Forbidden, $"Owner-only user GET {path} -> 403");
        }

        // (d) Cross-server rejection: Admin A (manages 1001) denied on Guild B (2002) for both GET and PUT
        foreach (var path in new[] { "/api/guilds/2002/leave", "/api/guilds/2002/message-logs" })
        {
            using var rCrossGet = new HttpRequestMessage(HttpMethod.Get, path);
            rCrossGet.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            Assert((await h.Client.SendAsync(rCrossGet)).StatusCode == HttpStatusCode.Forbidden, $"Cross-guild GET {path} -> 403");

            using var rCrossPut = new HttpRequestMessage(HttpMethod.Put, path);
            rCrossPut.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            rCrossPut.Headers.Add("RequestVerificationToken", csrfA);
            rCrossPut.Content = JsonContent.Create(new { enabled = true, channelId = "2201", editChannelId = "2201", deleteChannelId = "", ignoredChannelIds = Array.Empty<string>() });
            Assert((await h.Client.SendAsync(rCrossPut)).StatusCode == HttpStatusCode.Forbidden, $"Cross-guild PUT {path} -> 403");
        }

        // (e) Dual-qualification user (Owner + Guild A admin): allowed on Guild A (1001), denied on Guild B (2002)
        h.Perms.UserManagedGuilds[ownerOnlyUser] = ["1001"];
        using (var rDualOk = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/message-logs"))
        {
            rDualOk.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerOnlyUser);
            Assert((await h.Client.SendAsync(rDualOk)).StatusCode == HttpStatusCode.OK, "Dual-role owner+adminA allowed on Guild A message-logs");
        }
        using (var rDualDeny = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/2002/message-logs"))
        {
            rDualDeny.Headers.Add(TestHeaderAuthHandler.UserIdHeader, ownerOnlyUser);
            Assert((await h.Client.SendAsync(rDualDeny)).StatusCode == HttpStatusCode.Forbidden, "Dual-role owner+adminA denied on Guild B message-logs");
        }
        h.Perms.UserManagedGuilds.Remove(ownerOnlyUser);

        // 3. Channel ownership & send-permission validation
        //    - Leave channel cannot use readonly channel 1103 or Guild B's channel 2201
        using (var putLeaveReadonly = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/leave"))
        {
            putLeaveReadonly.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putLeaveReadonly.Headers.Add("RequestVerificationToken", csrfA);
            putLeaveReadonly.Content = JsonContent.Create(new SaveLeaveSettingRequest { Enabled = true, ChannelId = "1103" });
            Assert((await h.Client.SendAsync(putLeaveReadonly)).StatusCode == HttpStatusCode.BadRequest, "Readonly channel 1103 rejected as leave destination");
        }
        using (var putLeaveForeign = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/leave"))
        {
            putLeaveForeign.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putLeaveForeign.Headers.Add("RequestVerificationToken", csrfA);
            putLeaveForeign.Content = JsonContent.Create(new SaveLeaveSettingRequest { Enabled = true, ChannelId = "2201" });
            Assert((await h.Client.SendAsync(putLeaveForeign)).StatusCode == HttpStatusCode.BadRequest, "Foreign channel 2201 rejected as leave destination");
        }

        //    - Message logs: destination channel must be sendable (1103 rejected), ignored list rejects foreign channel 2201,
        //      but ignored list ALLOWS Guild A's readonly text channel 1103!
        using (var putMsgReadonlyDest = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/message-logs"))
        {
            putMsgReadonlyDest.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putMsgReadonlyDest.Headers.Add("RequestVerificationToken", csrfA);
            putMsgReadonlyDest.Content = JsonContent.Create(new SaveMessageLogSettingRequest
            {
                EditChannelId = "1103",
                DeleteChannelId = "",
                IgnoredChannelIds = []
            });
            Assert((await h.Client.SendAsync(putMsgReadonlyDest)).StatusCode == HttpStatusCode.BadRequest, "Readonly channel 1103 rejected as edit log destination");
        }
        using (var putMsgForeignIgnored = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/message-logs"))
        {
            putMsgForeignIgnored.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putMsgForeignIgnored.Headers.Add("RequestVerificationToken", csrfA);
            putMsgForeignIgnored.Content = JsonContent.Create(new SaveMessageLogSettingRequest
            {
                EditChannelId = "1101",
                DeleteChannelId = "1102",
                IgnoredChannelIds = ["2201"]
            });
            Assert((await h.Client.SendAsync(putMsgForeignIgnored)).StatusCode == HttpStatusCode.BadRequest, "Foreign channel 2201 rejected in ignored list");
        }

        // 4. Full Leave Notification lifecycle: Empty -> Pending -> Bot ACK Applied -> Failure rollback -> Disable -> Applied
        using (var getInitLeave = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/leave"))
        {
            getInitLeave.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var initLeave = await (await h.Client.SendAsync(getInitLeave)).Content.ReadFromJsonAsync<GuildLeaveViewDto>();
            Assert(initLeave!.CurrentStatusText == "尚未設定" && initLeave.AppliedConfig is null, "Initial leave state is 尚未設定");
        }

        using (var putLeave1 = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/leave"))
        {
            putLeave1.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putLeave1.Headers.Add("RequestVerificationToken", csrfA);
            putLeave1.Content = JsonContent.Create(new SaveLeaveSettingRequest { Enabled = true, ChannelId = "1102" });
            var resp = await h.Client.SendAsync(putLeave1);
            Assert(resp.StatusCode == HttpStatusCode.OK, "Valid leave setting saved as Pending");
            var view = await resp.Content.ReadFromJsonAsync<GuildLeaveViewDto>();
            Assert(view!.CurrentStatusText == "等待套用" && view.LatestAttempt?.Version == 1, "Leave v1 is 等待套用");
            Assert(view.AppliedConfig is null, "Leave AppliedConfig stays null until Bot ACK");
        }

        // Bot sync receives PendingLeaveDirectives; Bot ACKs success -> Applied!
        using (var syncLeave = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync"))
        {
            syncLeave.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            syncLeave.Content = JsonContent.Create(new BotSyncRequest
            {
                IsConnected = true,
                Guilds = [new BotGuildSnapshot { Id = "1001", Name = "Alpha Server", Channels = h.Perms.InstalledGuilds["1001"].Channels }]
            });
            var syncBody = await (await h.Client.SendAsync(syncLeave)).Content.ReadFromJsonAsync<BotSyncResponse>();
            Assert(syncBody!.PendingLeaveDirectives.Count == 1 && syncBody.PendingLeaveDirectives[0].ChannelId == "1102", "Bot sync receives pending leave directive v1");
        }
        using (var ackLeave1 = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack"))
        {
            ackLeave1.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            ackLeave1.Content = JsonContent.Create(new BotAckRequest { Kind = "leave", GuildId = "1001", Version = 1, Success = true });
            Assert((await h.Client.SendAsync(ackLeave1)).StatusCode == HttpStatusCode.OK, "Bot ACK leave v1 accepted");
        }

        // Failed v2 leave attempt keeps v1 (#general 1102) active; then v3 disables leave notification!
        using (var putLeave2 = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/leave"))
        {
            putLeave2.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putLeave2.Headers.Add("RequestVerificationToken", csrfA);
            putLeave2.Content = JsonContent.Create(new SaveLeaveSettingRequest { Enabled = true, ChannelId = "1101" });
            Assert((await h.Client.SendAsync(putLeave2)).StatusCode == HttpStatusCode.OK, "Leave v2 saved");
        }
        using (var ackLeave2Fail = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack"))
        {
            ackLeave2Fail.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            ackLeave2Fail.Content = JsonContent.Create(new BotAckRequest { Kind = "leave", GuildId = "1001", Version = 2, Success = false, Reason = "頻道已被刪除" });
            await h.Client.SendAsync(ackLeave2Fail);
        }
        using (var checkLeaveFail = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/leave"))
        {
            checkLeaveFail.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var lv = await (await h.Client.SendAsync(checkLeaveFail)).Content.ReadFromJsonAsync<GuildLeaveViewDto>();
            Assert(lv!.CurrentStatusText == "套用失敗" && lv.AppliedConfig?.ChannelId == "1102", "Failed leave v2 preserves active v1 channel 1102");
        }
        using (var putLeave3Disable = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/leave"))
        {
            putLeave3Disable.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putLeave3Disable.Headers.Add("RequestVerificationToken", csrfA);
            putLeave3Disable.Content = JsonContent.Create(new SaveLeaveSettingRequest { Enabled = false, ChannelId = "" });
            Assert((await h.Client.SendAsync(putLeave3Disable)).StatusCode == HttpStatusCode.OK, "Leave v3 disable saved");
        }
        using (var ackLeave3 = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack"))
        {
            ackLeave3.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            ackLeave3.Content = JsonContent.Create(new BotAckRequest { Kind = "leave", GuildId = "1001", Version = 3, Success = true });
            await h.Client.SendAsync(ackLeave3);
        }
        using (var checkLeaveDisabled = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/leave"))
        {
            checkLeaveDisabled.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var lv = await (await h.Client.SendAsync(checkLeaveDisabled)).Content.ReadFromJsonAsync<GuildLeaveViewDto>();
            Assert(lv!.CurrentStatusText == "已套用" && lv.AppliedConfig?.Enabled == false && lv.AppliedConfig.ChannelId == "", "Leave v3 disable is Applied");
        }

        // 5. Full Message Logs lifecycle: Save edit=1101, delete=1102, ignored=[1103] -> Pending -> Bot sync -> Bot ACK -> Applied
        using (var putMsg1 = new HttpRequestMessage(HttpMethod.Put, "/api/guilds/1001/message-logs"))
        {
            putMsg1.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            putMsg1.Headers.Add("RequestVerificationToken", csrfA);
            putMsg1.Content = JsonContent.Create(new SaveMessageLogSettingRequest
            {
                EditChannelId = "1101",
                DeleteChannelId = "1102",
                IgnoredChannelIds = ["1103", "1103"]
            });
            var resp = await h.Client.SendAsync(putMsg1);
            Assert(resp.StatusCode == HttpStatusCode.OK, "Valid message-log config (including readonly 1103 in ignored list) saved");
            var mv = await resp.Content.ReadFromJsonAsync<GuildMessageLogViewDto>();
            Assert(mv!.CurrentStatusText == "等待套用" && mv.LatestAttempt?.Version == 1, "Message log v1 is 等待套用");
            Assert(mv.LatestAttempt?.IgnoredChannelIds.SequenceEqual(["1103"]) == true, "Duplicate ignored channel IDs deduplicated");
        }
        using (var syncMsg = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync"))
        {
            syncMsg.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            syncMsg.Content = JsonContent.Create(new BotSyncRequest
            {
                IsConnected = true,
                Guilds = [new BotGuildSnapshot { Id = "1001", Name = "Alpha Server", Channels = h.Perms.InstalledGuilds["1001"].Channels }]
            });
            var syncBody = await (await h.Client.SendAsync(syncMsg)).Content.ReadFromJsonAsync<BotSyncResponse>();
            Assert(syncBody!.PendingMessageLogDirectives.Count == 1 && syncBody.PendingMessageLogDirectives[0].EditChannelId == "1101", "Bot sync receives pending message-log directive v1");
        }
        using (var ackMsg1 = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack"))
        {
            ackMsg1.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            ackMsg1.Content = JsonContent.Create(new BotAckRequest { Kind = "message_logs", GuildId = "1001", Version = 1, Success = true });
            Assert((await h.Client.SendAsync(ackMsg1)).StatusCode == HttpStatusCode.OK, "Bot ACK message_logs v1 accepted");
        }
        using (var getMsgApplied = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/message-logs"))
        {
            getMsgApplied.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var mv = await (await h.Client.SendAsync(getMsgApplied)).Content.ReadFromJsonAsync<GuildMessageLogViewDto>();
            Assert(mv!.CurrentStatusText == "已套用" &&
                   mv.AppliedConfig?.EditChannelId == "1101" &&
                   mv.AppliedConfig.DeleteChannelId == "1102" &&
                   mv.AppliedConfig.IgnoredChannelIds.SequenceEqual(["1103"]),
                "Message log v1 is Applied with edit=1101, delete=1102, ignored=[1103]");
        }

        // 6. Supabase Dual-Lifecycle Restart Retention for Leave & Message Logs (with opaque sb_secret_ key!)
        var fakePostgRest = new InMemoryPostgRestHandler { ExpectedApiKey = "sb_secret_dddddddddddd" };
        var httpFactory = new SingleClientFactory(new HttpClient(fakePostgRest));
        var supabaseOpts = Options.Create(new SupabaseOptions
        {
            Url = "https://supabase.test",
            ServiceRoleKey = "sb_secret_dddddddddddd"
        });
        var runtimeOpts = Options.Create(new PortalRuntimeOptions { MaxFailureRecords = 50 });
        var time = new FakeTimeProvider();

        var store1 = new PortalStateStore(
            new SupabaseWelcomePersistenceBackend(httpFactory, supabaseOpts),
            runtimeOpts,
            time,
            LoggerFactory.Create(_ => { }).CreateLogger<PortalStateStore>());

        await store1.SavePendingLeaveAsync("1001", "Alpha", new SaveLeaveSettingRequest { Enabled = true, ChannelId = "1102" }, adminA);
        Assert(await store1.ProcessBotAckAsync(new BotAckRequest { Kind = "leave", GuildId = "1001", Version = 1, Success = true }), "Supabase leave v1 ACKed");

        await store1.SavePendingMessageLogAsync("1001", "Alpha", new SaveMessageLogSettingRequest
        {
            EditChannelId = "1101",
            DeleteChannelId = "1102",
            IgnoredChannelIds = ["1103"]
        }, adminA);
        Assert(await store1.ProcessBotAckAsync(new BotAckRequest { Kind = "message_logs", GuildId = "1001", Version = 1, Success = true }), "Supabase msglog v1 ACKed");

        // Simulate Portal restart -> brand-new backend2 + store2 reading from Supabase
        var store2 = new PortalStateStore(
            new SupabaseWelcomePersistenceBackend(httpFactory, supabaseOpts),
            runtimeOpts,
            time,
            LoggerFactory.Create(_ => { }).CreateLogger<PortalStateStore>());

        var recoveredLeave = await store2.GetGuildLeaveViewAsync("1001", "Alpha");
        Assert(recoveredLeave.CurrentStatusText == "已套用" && recoveredLeave.AppliedConfig?.ChannelId == "1102", "Leave setting survives Portal restart in Supabase");

        var recoveredMsg = await store2.GetGuildMessageLogViewAsync("1001", "Alpha");
        Assert(recoveredMsg.CurrentStatusText == "已套用" &&
               recoveredMsg.AppliedConfig?.EditChannelId == "1101" &&
               recoveredMsg.AppliedConfig.DeleteChannelId == "1102" &&
               recoveredMsg.AppliedConfig.IgnoredChannelIds.SequenceEqual(["1103"]),
            "Message log setting survives Portal restart in Supabase");

        var untouchedB = await store2.GetGuildMessageLogViewAsync("2002", "Beta");
        Assert(untouchedB.CurrentStatusText == "尚未設定" && untouchedB.AppliedConfig is null, "Guild B remains isolated and unconfigured after Guild A changes");

        // Verify stale/unconfirmed Bot versions reported on `/internal/bot/sync` NEVER overwrite Supabase
        // AND `BotSyncResponse` returns complete `AuthoritativeLeave` & `AuthoritativeMessageLogs` (including `HasAppliedConfig=false` for unconfigured Guild B)
        var syncConvergence = await store2.ProcessBotSyncAsync(new BotSyncRequest
        {
            IsConnected = true,
            BotTag = "SuDo_bot#0001",
            Guilds =
            [
                new BotGuildSnapshot
                {
                    Id = "1001",
                    Name = "Alpha",
                    Channels = h.Perms.InstalledGuilds["1001"].Channels,
                    ActiveWelcome = new InitialWelcomeSeed
                    {
                        Enabled = false,
                        RemoveChannelId = "1101",
                        LeaveAppliedVersion = 99
                    },
                    ActiveMessageLog = new InitialMessageLogSeed
                    {
                        EditChannelId = "1102",
                        DeleteChannelId = "1101",
                        IgnoredChannelIds = [],
                        AppliedVersion = 99
                    }
                },
                new BotGuildSnapshot
                {
                    Id = "2002",
                    Name = "Beta",
                    Channels = h.Perms.InstalledGuilds["2002"].Channels,
                    ActiveWelcome = new InitialWelcomeSeed
                    {
                        Enabled = false,
                        RemoveChannelId = "2201",
                        LeaveAppliedVersion = 50
                    },
                    ActiveMessageLog = new InitialMessageLogSeed
                    {
                        EditChannelId = "2201",
                        AppliedVersion = 50
                    }
                }
            ]
        });

        var authLeaveA = syncConvergence.AuthoritativeLeave.Single(x => x.GuildId == "1001");
        Assert(authLeaveA.HasAppliedConfig && authLeaveA.Version == 1 && authLeaveA.ChannelId == "1102",
            "AuthoritativeLeave for Guild A must preserve DB v1 (1102) and reject unconfirmed Bot v99");
        var authLeaveB = syncConvergence.AuthoritativeLeave.Single(x => x.GuildId == "2002");
        Assert(!authLeaveB.HasAppliedConfig && authLeaveB.Version == 0 && authLeaveB.ChannelId == "",
            "AuthoritativeLeave for unconfigured Guild B must report HasAppliedConfig=false so Bot clears any stale local cache");

        var authMsgA = syncConvergence.AuthoritativeMessageLogs.Single(x => x.GuildId == "1001");
        Assert(authMsgA.HasAppliedConfig && authMsgA.Version == 1 && authMsgA.EditChannelId == "1101" && authMsgA.DeleteChannelId == "1102",
            "AuthoritativeMessageLogs for Guild A must preserve DB v1 (1101/1102) and reject unconfirmed Bot v99");
        var authMsgB = syncConvergence.AuthoritativeMessageLogs.Single(x => x.GuildId == "2002");
        Assert(!authMsgB.HasAppliedConfig && authMsgB.Version == 0 && authMsgB.EditChannelId == "",
            "AuthoritativeMessageLogs for unconfigured Guild B must report HasAppliedConfig=false");

        // Also verify Portal UI view DTOs keep showing DB v1 destinations while v2 is Pending or superseded,
        // and reject superseded ACK (`updated == false`) without changing AppliedConfig
        await store2.SavePendingLeaveAsync("1001", "Alpha", new SaveLeaveSettingRequest { Enabled = true, ChannelId = "1101" }, adminA);
        await store2.SavePendingMessageLogAsync("1001", "Alpha", new SaveMessageLogSettingRequest { EditChannelId = "1102", DeleteChannelId = "1101", IgnoredChannelIds = [] }, adminA);
        var pendingLeaveView = await store2.GetGuildLeaveViewAsync("1001", "Alpha");
        var pendingMsgView = await store2.GetGuildMessageLogViewAsync("1001", "Alpha");
        Assert(pendingLeaveView.CurrentStatusText == "等待套用" && pendingLeaveView.AppliedConfig?.ChannelId == "1102",
            "While Leave v2 is Pending (before DB accepts ACK), Portal view still displays Applied v1 channel 1102");
        Assert(pendingMsgView.CurrentStatusText == "等待套用" && pendingMsgView.AppliedConfig?.EditChannelId == "1101" && pendingMsgView.AppliedConfig.DeleteChannelId == "1102",
            "While MessageLog v2 is Pending (before DB accepts ACK), Portal view still displays Applied v1 channels 1101/1102");

        // Supersede v2 with v3 before ACK(v2) arrives -> ProcessBotAckAsync(v2) must return false and keep Applied v1!
        await store2.SavePendingLeaveAsync("1001", "Alpha", new SaveLeaveSettingRequest { Enabled = true, ChannelId = "1101" }, adminA);
        await store2.SavePendingMessageLogAsync("1001", "Alpha", new SaveMessageLogSettingRequest { EditChannelId = "1102", DeleteChannelId = "1101", IgnoredChannelIds = [] }, adminA);
        Assert(!await store2.ProcessBotAckAsync(new BotAckRequest { Kind = "leave", GuildId = "1001", Version = 2, Success = true }),
            "Superseded Leave v2 ACK must be rejected by DB (return false)");
        Assert(!await store2.ProcessBotAckAsync(new BotAckRequest { Kind = "message_logs", GuildId = "1001", Version = 2, Success = true }),
            "Superseded MessageLog v2 ACK must be rejected by DB (return false)");
        Assert((await store2.GetGuildLeaveViewAsync("1001", "Alpha")).AppliedConfig?.ChannelId == "1102",
            "After superseded Leave v2 ACK is rejected, Portal view AppliedConfig remains 1102");
        Assert((await store2.GetGuildMessageLogViewAsync("1001", "Alpha")).AppliedConfig?.EditChannelId == "1101",
            "After superseded MessageLog v2 ACK is rejected, Portal view AppliedConfig remains 1101");

        // 7. Frontend JS race test: Select A -> rapidly switch to B while A's /message-logs is still in flight ->
        //    A arrives LAST -> UI and PUT /api/guilds/2002/message-logs MUST strictly correspond to Guild B!
        var scriptMatch = Regex.Match(msgLogPageHtml, "<script>([\\s\\S]*?)</script>", RegexOptions.IgnoreCase);
        Assert(scriptMatch.Success, "Server script extracted for Batch 1 race test");

        var csrfDual = await h.FetchCsrfTokenAsync(adminDualGuild);
        var jsRace = $$"""
            const csrfToken = {{JsonSerializer.Serialize(csrfDual)}};
            const elements = new Map();
            class MockEl {
              constructor(tag, id = '') {
                this.tagName = tag.toUpperCase();
                this.id = id;
                this.className = '';
                this.textContent = '';
                this._innerHTML = '';
                this._value = '';
                this.disabled = false;
                this.checked = false;
                this.style = {};
                this.children = [];
                this._attrs = new Map();
                this._listeners = new Map();
                this.classList = {
                  add: (...c) => { const s = new Set(this.className.split(/\s+/).filter(Boolean)); c.forEach(x => s.add(x)); this.className = [...s].join(' '); },
                  remove: (...c) => { const s = new Set(this.className.split(/\s+/).filter(Boolean)); c.forEach(x => s.delete(x)); this.className = [...s].join(' '); },
                  toggle: (c, f) => { const s = new Set(this.className.split(/\s+/).filter(Boolean)); const w = f === undefined ? !s.has(c) : !!f; if (w) s.add(c); else s.delete(c); this.className = [...s].join(' '); return w; },
                  contains: (c) => this.className.split(/\s+/).filter(Boolean).includes(c)
                };
              }
              get innerHTML() { return this._innerHTML; }
              set innerHTML(v) { this._innerHTML = String(v); if (v === '') { this.children = []; if (this.tagName === 'SELECT') this._value = ''; } }
              get value() { return this._value; }
              set value(v) { this._value = String(v ?? ''); }
              focus() {}
              appendChild(ch) { this.children.push(ch); if (this.tagName === 'SELECT' && this.children.length === 1 && this._value === '') this._value = ch.value; return ch; }
              setAttribute(k, v) { this._attrs.set(k, String(v)); }
              getAttribute(k) { return this._attrs.get(k) ?? null; }
              removeAttribute(k) { this._attrs.delete(k); }
              addEventListener(t, fn) { if (!this._listeners.has(t)) this._listeners.set(t, []); this._listeners.get(t).push(fn); }
              async dispatchAsync(t) { for (const fn of (this._listeners.get(t) || [])) await fn({ type: t, preventDefault() {} }); }
            }
            const ids = [
              ['main-content', 'main'], ['erp-sidebar', 'aside'], ['sidebar-backdrop', 'div'], ['sidebar-toggle-btn', 'button'],
              ['theme-toggle-btn', 'button'], ['theme-toggle-icon', 'span'], ['theme-toggle-label', 'span'],
              ['guild-select', 'select'], ['topbar-active-guild', 'span'], ['sidebar-guild-indicator', 'div'],
              ['server-breadcrumb-current', 'span'], ['summary-guild-name', 'div'], ['summary-guild-id', 'span'],
              ['server-conn-banner', 'div'], ['server-conn-text', 'span'], ['summary-next-step', 'p'],
              ['unsaved-indicator', 'span'], ['server-empty-guide', 'section'], ['guild-settings-panel', 'section'],
              ['panel-guild-title', 'h1'], ['apply-status-badge', 'span'], ['apply-version-label', 'dd'],
              ['applied-version-val', 'dd'], ['applied-channel-val', 'dd'], ['ui-alert', 'div'], ['failure-box', 'div'],
              ['overview-applied-text', 'p'], ['overview-leave-text', 'p'], ['overview-latest-text', 'p'],
              ['overview-bot-badge', 'span'], ['overview-channel-stats', 'p'], ['overview-msglog-summary', 'p'],
              ['applied-summary-text', 'span'], ['enabled-true', 'input'], ['enabled-false', 'input'],
              ['welcome-fields', 'div'], ['channel-select', 'select'], ['welcome-message', 'textarea'],
              ['msg-char-count', 'span'], ['welcome-form', 'form'], ['save-welcome-btn', 'button'], ['reload-guild-btn', 'button'],
              ['overview-reload-btn', 'button'], ['goto-welcome-btn', 'button'], ['goto-msglogs-btn', 'button'],
              ['leave-form', 'form'], ['leave-enabled-true', 'input'], ['leave-enabled-false', 'input'],
              ['leave-fields', 'div'], ['leave-channel-select', 'select'], ['save-leave-btn', 'button'], ['reload-leave-btn', 'button'],
              ['leave-alert', 'div'], ['leave-failure-box', 'div'], ['leave-status-badge', 'span'],
              ['leave-applied-version-val', 'dd'], ['leave-applied-channel-val', 'dd'], ['leave-version-label', 'dd'],
              ['leave-applied-summary-text', 'span'], ['leave-next-step', 'p'],
              ['msglog-form', 'form'], ['msglog-edit-channel-select', 'select'], ['msglog-delete-channel-select', 'select'],
              ['msglog-ignored-list', 'div'], ['msglog-ignored-count', 'span'], ['msglog-clear-ignored-btn', 'button'],
              ['save-msglog-btn', 'button'], ['reload-msglog-btn', 'button'], ['msglog-alert', 'div'], ['msglog-failure-box', 'div'],
              ['msglog-status-badge', 'span'], ['msglog-applied-version-val', 'dd'], ['msglog-applied-edit-val', 'dd'],
              ['msglog-applied-delete-val', 'dd'], ['msglog-applied-ignored-count-val', 'dd'], ['msglog-version-label', 'dd'],
              ['msglog-applied-ignored-text', 'span'], ['msglog-next-step', 'p'],
              ['nav-server-overview', 'a'], ['nav-server-welcome', 'a'], ['nav-server-message-logs', 'a'],
              ['server-tab-overview', 'div'], ['server-tab-welcome', 'div'], ['server-tab-message-logs', 'div'],
              ['unsaved-confirm-modal', 'div'], ['cancel-switch-btn', 'button'], ['confirm-switch-btn', 'button']
            ];
            for (const [id, tag] of ids) elements.set(id, new MockEl(tag, id));
            elements.get('main-content').setAttribute('data-initial-tab', 'message-logs');
            elements.get('unsaved-confirm-modal').className = 'modal-backdrop hidden';
            const optA = new MockEl('option'); optA.value = '1001'; optA.setAttribute('data-guild-name', 'Alpha Server');
            const optB = new MockEl('option'); optB.value = '2002'; optB.setAttribute('data-guild-name', 'Beta Server');
            elements.get('guild-select').appendChild(optA);
            elements.get('guild-select').appendChild(optB);

            const meta = new MockEl('meta'); meta.setAttribute('content', csrfToken);
            globalThis.document = {
              documentElement: new MockEl('html'),
              getElementById: (id) => elements.get(id) ?? null,
              querySelector: (s) => s === 'meta[name="csrf-token"]' ? meta : null,
              createElement: (t) => new MockEl(t)
            };
            globalThis.localStorage = { getItem: () => 'light', setItem() {} };
            globalThis.matchMedia = () => ({ matches: false, addEventListener() {} });
            const realSetInterval = globalThis.setInterval;
            globalThis.setInterval = (fn, ms) => { const t = realSetInterval(fn, ms); if (t?.unref) t.unref(); return t; };

            let resolveLateMsgA;
            const gateMsgA = new Promise(r => { resolveLateMsgA = r; });
            const putLog = [];
            let failNextMsgLogB = true;

            globalThis.fetch = async (url, init = {}) => {
              const u = String(url);
              if ((init.method || 'GET') === 'PUT') {
                const parsed = JSON.parse(init.body);
                putLog.push({ url: u, body: parsed });
                return {
                  ok: true, status: 200,
                  async json() {
                    return {
                      guildId: '2002', guildName: 'Beta Server', currentStatusText: '等待套用',
                      sendableChannels: [{ id: '2201', name: 'lobby' }],
                      allTextChannels: [{ id: '2201', name: 'lobby' }],
                      appliedConfig: { version: 1, editChannelId: '2201', editChannelName: 'lobby', deleteChannelId: '', deleteChannelName: '', ignoredChannelIds: [], ignoredChannels: [], updatedAtDisplay: 'prev' },
                      latestAttempt: { version: 2, editChannelId: parsed.editChannelId, deleteChannelId: parsed.deleteChannelId, ignoredChannelIds: parsed.ignoredChannelIds, status: 'Pending', statusText: '等待套用', updatedAtDisplay: 'now' }
                    };
                  }
                };
              }
              if (u.endsWith('/1001/welcome')) {
                return { ok: true, status: 200, async json() { return { guildId: '1001', guildName: 'Alpha Server', currentStatusText: '已套用', sendableChannels: [{ id: '1101', name: 'welcome' }], allTextChannels: [{ id: '1101', name: 'welcome' }] }; } };
              }
              if (u.endsWith('/2002/welcome')) {
                return { ok: true, status: 200, async json() { return { guildId: '2002', guildName: 'Beta Server', currentStatusText: '已套用', sendableChannels: [{ id: '2201', name: 'lobby' }], allTextChannels: [{ id: '2201', name: 'lobby' }] }; } };
              }
              if (u.endsWith('/1001/message-logs')) {
                await gateMsgA;
                return {
                  ok: true, status: 200,
                  async json() {
                    return {
                      guildId: '1001', guildName: 'Alpha Server', currentStatusText: '已套用',
                      sendableChannels: [{ id: '1101', name: 'welcome' }],
                      allTextChannels: [{ id: '1101', name: 'welcome' }],
                      appliedConfig: { version: 1, editChannelId: '1101', editChannelName: 'welcome', deleteChannelId: '', deleteChannelName: '', ignoredChannelIds: [], ignoredChannels: [], updatedAtDisplay: 'now' }
                    };
                  }
                };
              }
              if (u.endsWith('/2002/message-logs')) {
                if (failNextMsgLogB) {
                  failNextMsgLogB = false;
                  return { ok: false, status: 503, async json() { return { error: '暫時無法讀取訊息紀錄設定', traceId: 'T-1' }; } };
                }
                return {
                  ok: true, status: 200,
                  async json() {
                    return {
                      guildId: '2002', guildName: 'Beta Server', currentStatusText: '尚未設定',
                      sendableChannels: [{ id: '2201', name: 'lobby' }],
                      allTextChannels: [{ id: '2201', name: 'lobby' }],
                      appliedConfig: null, latestAttempt: null
                    };
                  }
                };
              }
              throw new Error('Unexpected fetch: ' + u);
            };

            function assert(c, m) { if (!c) { console.error('BATCH1_JS_FAIL: ' + m); process.exit(1); } }
            async function flush() { for (let i = 0; i < 10; i++) await new Promise(r => setTimeout(r, 5)); }

            (function () {
              {{scriptMatch.Groups[1].Value}}
            })();

            // Select A (1001) -> message-logs request blocks -> rapidly switch to B (2002)
            elements.get('guild-select').value = '1001';
            await elements.get('guild-select').dispatchAsync('change');
            assert(elements.get('save-msglog-btn').disabled === true, 'Save msglog disabled while loading A');

            elements.get('guild-select').value = '2002';
            await elements.get('guild-select').dispatchAsync('change');
            await flush();

            // First read on B simulated 503 -> must show 讀取失敗 & keep Save disabled!
            assert(elements.get('msglog-status-badge').textContent === '讀取失敗', 'HTTP 503 on message-logs shows 讀取失敗');
            assert(elements.get('save-msglog-btn').disabled === true, 'Save msglog remains disabled on read failure');

            // Click Reload on message-logs -> recovers B cleanly
            await elements.get('reload-msglog-btn').dispatchAsync('click');
            await flush();
            assert(elements.get('msglog-status-badge').textContent === '尚未設定', 'Reload recovers Guild B empty state');
            assert(elements.get('save-msglog-btn').disabled === false, 'Save msglog enabled after B loads');

            // Late response from A arrives LAST -> must NOT overwrite B!
            resolveLateMsgA();
            await flush();
            assert(elements.get('msglog-status-badge').textContent === '尚未設定', 'Late Guild A response ignored for Guild B');

            // Edit Guild B message logs (select 2201 + check ignored checkbox) -> triggers unsaved prompt on server switch!
            elements.get('msglog-edit-channel-select').value = '2201';
            await elements.get('msglog-edit-channel-select').dispatchAsync('change');
            const firstCb = elements.get('msglog-ignored-list').children[0]._checkbox;
            firstCb.checked = true;
            await firstCb.dispatchAsync('change');
            assert(!elements.get('unsaved-indicator').classList.contains('hidden'), 'Dirty message-log form shows unsaved badge');

            // Submit Save -> must send PUT to /api/guilds/2002/message-logs!
            await elements.get('msglog-form').dispatchAsync('submit');
            await flush();
            assert(putLog.length === 1 && putLog[0].url === '/api/guilds/2002/message-logs', 'PUT sent to Guild B 2002');
            assert(putLog[0].body.editChannelId === '2201' && putLog[0].body.ignoredChannelIds[0] === '2201', 'PUT payload matches Guild B selections');
            assert(elements.get('msglog-status-badge').textContent === '等待套用', 'After save shows 等待套用');
            assert(elements.get('msglog-applied-edit-val').textContent.includes('2201'), 'Portal UI displays active AppliedConfig destination channel while new version is 等待套用');

            console.log('BATCH1_GUILD_SETTINGS_OK');
            process.exit(0);
            """;

        var psiRace = new ProcessStartInfo("node", "--input-type=module -")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var procRace = Process.Start(psiRace)!;
        await procRace.StandardInput.WriteAsync(jsRace);
        procRace.StandardInput.Close();
        var outRace = await procRace.StandardOutput.ReadToEndAsync();
        var errRace = await procRace.StandardError.ReadToEndAsync();
        await procRace.WaitForExitAsync();
        Assert(procRace.ExitCode == 0 && outRace.Contains("BATCH1_GUILD_SETTINGS_OK", StringComparison.Ordinal),
            $"Batch 1 JS test failed (exit={procRace.ExitCode}): {errRace} {outRace}");
    }

    private async Task TestTicketCenterMvpAsync()
    {
        await using var h = await TestServerHarness.StartAsync();
        await SeedTwoGuildsAsync(h);

        h.Perms.GuildCategories["1001"] =
        [
            new GuildCategoryInfo { Id = "4101", Name = "Active Tickets", CanManageCategory = true },
            new GuildCategoryInfo { Id = "4102", Name = "Archived Tickets", CanManageCategory = true }
        ];
        h.Perms.GuildRoles["1001"] =
        [
            new GuildRoleInfo { Id = "7101", Name = "Support Staff" }
        ];
        h.Perms.GuildCategories["2002"] =
        [
            new GuildCategoryInfo { Id = "4201", Name = "Beta Open", CanManageCategory = true },
            new GuildCategoryInfo { Id = "4202", Name = "Beta Archive", CanManageCategory = true }
        ];
        h.Perms.GuildRoles["2002"] =
        [
            new GuildRoleInfo { Id = "7201", Name = "Beta Staff" }
        ];

        const string adminA = "440000000000000001";
        const string supportOnlyUser = "440000000000000099"; // Holds Discord support role, NOT server Owner/Administrator
        const string dualAdmin = "440000000000000002";
        h.Perms.UserManagedGuilds[adminA] = ["1001"];
        h.Perms.UserManagedGuilds[dualAdmin] = ["1001", "2002"];

        var csrfA = await h.FetchCsrfTokenAsync(adminA);

        // 1. Unauthenticated (401), support-role-only (403), and cross-guild (403) rejections
        Assert((await h.Client.GetAsync("/api/guilds/1001/tickets")).StatusCode == HttpStatusCode.Unauthorized, "Unauth GET tickets 401");
        using (var supGet = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/tickets"))
        {
            supGet.Headers.Add(TestHeaderAuthHandler.UserIdHeader, supportOnlyUser);
            Assert((await h.Client.SendAsync(supGet)).StatusCode == HttpStatusCode.Forbidden, "Support-role-only user must NOT access Portal management (403)");
        }
        using (var crossGet = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/2002/tickets"))
        {
            crossGet.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            Assert((await h.Client.SendAsync(crossGet)).StatusCode == HttpStatusCode.Forbidden, "Admin A denied Guild B tickets (403)");
        }

        // 2. Publish before saving settings -> 400
        using (var earlyPub = new HttpRequestMessage(HttpMethod.Post, "/api/guilds/1001/tickets/publish"))
        {
            earlyPub.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            earlyPub.Headers.Add("RequestVerificationToken", csrfA);
            Assert((await h.Client.SendAsync(earlyPub)).StatusCode == HttpStatusCode.BadRequest, "Publish before saving settings must return 400");
        }

        // 3. Cross-guild channel / category / role IDs, text channel in category slot, @everyone role, and missing Bot permission -> 400
        var validCategories = new List<TicketCategoryDto>
        {
            new() { CategoryId = "general", Name = "一般諮詢", Description = "常見問題", Enabled = true, SortOrder = 1 },
            new() { CategoryId = "billing", Name = "帳務支援", Description = "訂單查詢", Enabled = true, SortOrder = 2 }
        };

        async Task<HttpResponseMessage> PutSettingsAsync(string uid, string tok, string gid, SaveTicketSettingsRequest req)
        {
            using var msg = new HttpRequestMessage(HttpMethod.Put, $"/api/guilds/{gid}/tickets/settings");
            msg.Headers.Add(TestHeaderAuthHandler.UserIdHeader, uid);
            msg.Headers.Add("RequestVerificationToken", tok);
            msg.Content = JsonContent.Create(req);
            return await h.Client.SendAsync(msg);
        }

        // Cross-guild role (7201 belongs to Guild 2002, not 1001)
        using (var badRoleResp = await PutSettingsAsync(adminA, csrfA, "1001", new SaveTicketSettingsRequest
        {
            PanelLocale = "zh-TW",
            PanelChannelId = "1101",
            OpenCategoryId = "4101",
            ArchiveCategoryId = "4102",
            SupportRoleIds = ["7201"],
            Categories = validCategories
        }))
        {
            Assert(badRoleResp.StatusCode == HttpStatusCode.BadRequest, "Cross-guild support role must return 400");
        }

        // Passing a text channel ID (1101) into openCategoryId (must be Discord CategoryChannel!)
        using (var textAsCatResp = await PutSettingsAsync(adminA, csrfA, "1001", new SaveTicketSettingsRequest
        {
            PanelLocale = "zh-TW",
            PanelChannelId = "1101",
            OpenCategoryId = "1101",
            ArchiveCategoryId = "4102",
            SupportRoleIds = ["7101"],
            Categories = validCategories
        }))
        {
            Assert(textAsCatResp.StatusCode == HttpStatusCode.BadRequest, "Text channel ID passed as Discord category must return 400");
        }

        // Missing Bot Manage Channels permission -> 400 with actionable message
        h.Perms.GuildBotPerms["1001"] = new GuildBotPermissionsInfo { CanManageChannels = false, CanManageRoles = true };
        using (var missingPermResp = await PutSettingsAsync(adminA, csrfA, "1001", new SaveTicketSettingsRequest
        {
            PanelLocale = "zh-TW",
            PanelChannelId = "1101",
            OpenCategoryId = "4101",
            ArchiveCategoryId = "4102",
            SupportRoleIds = ["7101"],
            Categories = validCategories
        }))
        {
            Assert(missingPermResp.StatusCode == HttpStatusCode.BadRequest, "Missing Bot Manage Channels must return 400");
            var errJson = await missingPermResp.Content.ReadAsStringAsync();
            Assert(errJson.Contains("Manage Channels"), "Error must explain missing Manage Channels permission");
        }
        h.Perms.GuildBotPerms.Remove("1001");

        // 4. Separated Save vs Publish lifecycle:
        //    - PUT /settings saves v1 with PublishStatus = Unpublished and emits ZERO PendingTicketPanelDirectives
        using (var saveOkResp = await PutSettingsAsync(adminA, csrfA, "1001", new SaveTicketSettingsRequest
        {
            PanelLocale = "zh-TW",
            PanelTitle = "Alpha 客服工單",
            PanelDescription = "點擊按鈕開單",
            PanelChannelId = "1101",
            OpenCategoryId = "4101",
            ArchiveCategoryId = "4102",
            SupportRoleIds = ["7101"],
            Categories = validCategories
        }))
        {
            Assert(saveOkResp.StatusCode == HttpStatusCode.OK, "Valid ticket settings save returns 200");
            var savedView = await saveOkResp.Content.ReadFromJsonAsync<GuildTicketCenterViewDto>();
            Assert(savedView!.Settings.IsConfigured, "Settings marked IsConfigured");
            Assert(savedView.Settings.PublishStatus == "Unpublished", "Save alone must NOT publish (Unpublished)");
        }

        using (var syncNoPub = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync"))
        {
            syncNoPub.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            syncNoPub.Content = JsonContent.Create(new BotSyncRequest
            {
                IsConnected = true,
                Guilds = [new BotGuildSnapshot { Id = "1001", Name = "Alpha Server", Channels = h.Perms.InstalledGuilds["1001"].Channels }]
            });
            var syncBody = await (await h.Client.SendAsync(syncNoPub)).Content.ReadFromJsonAsync<BotSyncResponse>();
            Assert(syncBody!.PendingTicketPanelDirectives.Count == 0, "Save without Publish must emit 0 PendingTicketPanelDirectives");
        }

        //    - POST /publish sets PublishStatus = Pending (pv1) -> Bot sync receives directive -> Bot ACK fail -> retry -> Bot ACK Published!
        using (var pubReq1 = new HttpRequestMessage(HttpMethod.Post, "/api/guilds/1001/tickets/publish"))
        {
            pubReq1.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            pubReq1.Headers.Add("RequestVerificationToken", csrfA);
            var pubResp1 = await h.Client.SendAsync(pubReq1);
            Assert(pubResp1.StatusCode == HttpStatusCode.OK, "POST /publish returns 200");
            var pubView1 = await pubResp1.Content.ReadFromJsonAsync<GuildTicketCenterViewDto>();
            Assert(pubView1!.Settings.PublishStatus == "Pending" && pubView1.Settings.PublishVersion == 1, "Publish queues pv1 Pending");
        }

        using (var syncWithPub = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/sync"))
        {
            syncWithPub.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            syncWithPub.Content = JsonContent.Create(new BotSyncRequest
            {
                IsConnected = true,
                Guilds = [new BotGuildSnapshot { Id = "1001", Name = "Alpha Server", Channels = h.Perms.InstalledGuilds["1001"].Channels }]
            });
            var syncBody = await (await h.Client.SendAsync(syncWithPub)).Content.ReadFromJsonAsync<BotSyncResponse>();
            Assert(syncBody!.PendingTicketPanelDirectives.Count == 1, "Publish emits 1 PendingTicketPanelDirective");
            Assert(syncBody.PendingTicketPanelDirectives[0].PublishVersion == 1, "Directive publishVersion is 1");
        }

        // Bot reports publish failure on pv1 -> status becomes Failed, then retry pv2 -> ACK success -> Published!
        using (var ackFail = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack"))
        {
            ackFail.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            ackFail.Content = JsonContent.Create(new BotAckRequest
            {
                Kind = "ticket_panel",
                GuildId = "1001",
                Version = 1,
                Success = false,
                Reason = "頻道權限不足"
            });
            Assert((await h.Client.SendAsync(ackFail)).StatusCode == HttpStatusCode.OK, "ACK fail 200");
        }

        using (var pubRetry = new HttpRequestMessage(HttpMethod.Post, "/api/guilds/1001/tickets/publish"))
        {
            pubRetry.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            pubRetry.Headers.Add("RequestVerificationToken", csrfA);
            var retryView = await (await h.Client.SendAsync(pubRetry)).Content.ReadFromJsonAsync<GuildTicketCenterViewDto>();
            Assert(retryView!.Settings.PublishVersion == 2 && retryView.Settings.PublishStatus == "Pending", "Retry queues pv2 Pending");
        }

        using (var ackOk = new HttpRequestMessage(HttpMethod.Post, "/internal/bot/ack"))
        {
            ackOk.Headers.Add(PortalAppHost.BotSecretHeaderName, TestServerHarness.SharedSecret);
            ackOk.Content = JsonContent.Create(new BotAckRequest
            {
                Kind = "ticket_panel",
                GuildId = "1001",
                Version = 2,
                Success = true,
                ChannelId = "1101",
                MessageId = "990011"
            });
            Assert((await h.Client.SendAsync(ackOk)).StatusCode == HttpStatusCode.OK, "ACK ok 200");
        }

        // 5. Seed tickets on Guild A & Guild B to verify queue filters, cross-guild ticketId rejection, and deleted channel display!
        var fileBackend = (FileWelcomePersistenceBackend)h.App.Services.GetRequiredService<IWelcomePersistenceBackend>();
        var now = h.Time.GetUtcNow();
        await fileBackend.UpsertTicketRecordAsync(new GuildTicketRecord
        {
            Id = 101,
            GuildId = "1001",
            TicketNumber = 1,
            RequesterUserId = "2001",
            CategoryId = "general",
            CategoryName = "一般諮詢",
            Status = "Open",
            ChannelId = "5501",
            ChannelExists = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await fileBackend.UpsertTicketRecordAsync(new GuildTicketRecord
        {
            Id = 102,
            GuildId = "1001",
            TicketNumber = 2,
            RequesterUserId = "2002",
            CategoryId = "billing",
            CategoryName = "帳務支援",
            Status = "Claimed",
            ClaimedByUserId = "3101",
            ClaimedByDisplayName = "StaffOne",
            ChannelId = "5502",
            ChannelExists = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await fileBackend.UpsertTicketRecordAsync(new GuildTicketRecord
        {
            Id = 103,
            GuildId = "1001",
            TicketNumber = 3,
            RequesterUserId = "2003",
            CategoryId = "general",
            CategoryName = "一般諮詢",
            Status = "Closed",
            ClaimedByUserId = "3101",
            ClaimedByDisplayName = "StaffOne",
            ChannelId = "5503",
            ChannelExists = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await fileBackend.UpsertTicketRecordAsync(new GuildTicketRecord
        {
            Id = 201,
            GuildId = "2002",
            TicketNumber = 1,
            RequesterUserId = "2099",
            CategoryId = "beta_cat",
            CategoryName = "Beta Support",
            Status = "Open",
            ChannelId = "6601",
            ChannelExists = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        // Cross-guild ticketId query (?ticketId=201 against guild 1001) MUST be rejected with 403!
        using (var crossTicketReq = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/tickets?ticketId=201"))
        {
            crossTicketReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            Assert((await h.Client.SendAsync(crossTicketReq)).StatusCode == HttpStatusCode.Forbidden, "Cross-guild ticketId must return 403");
        }

        // Default filter (`active`) returns #0002 and #0001 (excludes Closed #0003 and Beta #201)
        using (var defaultQueueReq = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/tickets"))
        {
            defaultQueueReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var qView = await (await h.Client.SendAsync(defaultQueueReq)).Content.ReadFromJsonAsync<GuildTicketCenterViewDto>();
            Assert(qView!.Settings.PublishStatus == "Published" && qView.Settings.PublishedMessageId == "990011", "Panel shows Published");
            Assert(qView.Tickets.Count == 2, "Default active filter returns 2 active tickets");
            Assert(qView.Tickets[0].TicketNumberDisplay == "#0002" && qView.Tickets[0].ClaimedByDisplay.Contains("StaffOne"), "#0002 shows StaffOne");
            Assert(qView.QueueCounts.ClosedCount == 1 && qView.QueueCounts.ActiveCount == 2, "Queue summary counts accurate");
        }

        // Closed filter shows #0003 with ChannelExists == false (empty DiscordChannelUrl -> UI renders `頻道已不存在`)
        using (var closedQueueReq = new HttpRequestMessage(HttpMethod.Get, "/api/guilds/1001/tickets?status=closed"))
        {
            closedQueueReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, adminA);
            var closedView = await (await h.Client.SendAsync(closedQueueReq)).Content.ReadFromJsonAsync<GuildTicketCenterViewDto>();
            Assert(closedView!.Tickets.Count == 1 && closedView.Tickets[0].TicketNumberDisplay == "#0003", "Closed filter returns #0003");
            Assert(!closedView.Tickets[0].ChannelExists && string.IsNullOrEmpty(closedView.Tickets[0].DiscordChannelUrl), "Deleted channel flagged");
        }

        // 6. Supabase persistence & restart recovery test via InMemoryPostgRestHandler
        var fakePg = new InMemoryPostgRestHandler { ExpectedApiKey = "sb_secret_ticket_pg" };
        var sbOpts = Options.Create(new SupabaseOptions { Url = "https://supabase.test", ServiceRoleKey = "sb_secret_ticket_pg" });
        var rtOpts = Options.Create(new PortalRuntimeOptions { MaxFailureRecords = 50 });
        var sbStore1 = new PortalStateStore(
            new SupabaseWelcomePersistenceBackend(new SingleClientFactory(new HttpClient(fakePg)), sbOpts),
            rtOpts,
            h.Time,
            LoggerFactory.Create(_ => { }).CreateLogger<PortalStateStore>());

        await sbStore1.SaveTicketSettingsAsync("1001", "Alpha", new SaveTicketSettingsRequest
        {
            PanelLocale = "ja",
            PanelTitle = "サポート窓口",
            PanelChannelId = "1101",
            OpenCategoryId = "4101",
            ArchiveCategoryId = "4102",
            SupportRoleIds = ["7101"],
            Categories = validCategories
        }, "9001");
        await sbStore1.RequestTicketPanelPublishAsync("1001", "Alpha", "9001");
        await sbStore1.ProcessBotAckAsync(new BotAckRequest
        {
            Kind = "ticket_panel",
            GuildId = "1001",
            Version = 1,
            Success = true,
            ChannelId = "1101",
            MessageId = "888777"
        });

        // Fresh PortalStateStore after service restart preserves published panel & settings!
        var sbStore2 = new PortalStateStore(
            new SupabaseWelcomePersistenceBackend(new SingleClientFactory(new HttpClient(fakePg)), sbOpts),
            rtOpts,
            h.Time,
            LoggerFactory.Create(_ => { }).CreateLogger<PortalStateStore>());
        var recoveredTicketView = await sbStore2.GetGuildTicketCenterViewAsync("1001", "Alpha");
        Assert(recoveredTicketView.Settings.PanelLocale == "ja", "Panel locale ja survived restart");
        Assert(recoveredTicketView.Settings.PublishStatus == "Published" && recoveredTicketView.Settings.PublishedMessageId == "888777", "Published panel survived restart");

        // 7. Frontend JS test: Ticket Center guild-switch delayed-response race, error recovery, queue rendering & save/publish separation!
        var dualCsrf = await h.FetchCsrfTokenAsync(dualAdmin);
        string portalHtml;
        using (var pageReq = new HttpRequestMessage(HttpMethod.Get, "/?mode=server&tab=ticket-center"))
        {
            pageReq.Headers.Add(TestHeaderAuthHandler.UserIdHeader, dualAdmin);
            var pageResp = await h.Client.SendAsync(pageReq);
            Assert(pageResp.StatusCode == HttpStatusCode.OK, "GET /?mode=server&tab=ticket-center returns 200");
            portalHtml = await pageResp.Content.ReadAsStringAsync();
            Assert(portalHtml.Contains("nav-server-ticket-center") && portalHtml.Contains("工單中心"), "Sidebar includes 工單中心");
        }

        var serverUri = h.Client.BaseAddress!;
        var cookieHeader = string.Join(
            "; ",
            ((HttpClientHandler)GetFieldHandler(h)).CookieContainer
                .GetCookies(serverUri)
                .Cast<Cookie>()
                .Select(c => $"{c.Name}={c.Value}"));
        var scriptMatch = Regex.Match(portalHtml, @"<script>\s*([\s\S]*?)\s*</script>", RegexOptions.RightToLeft);
        Assert(scriptMatch.Success, "Inline script found");
        var portalScript = scriptMatch.Groups[1].Value;

        var ticketRaceJs = $$"""
            const baseUrl = {{JsonSerializer.Serialize(serverUri.ToString().TrimEnd('/'))}};
            const authUserId = {{JsonSerializer.Serialize(dualAdmin)}};
            const csrfTokenValue = {{JsonSerializer.Serialize(dualCsrf)}};
            const cookieHeader = {{JsonSerializer.Serialize(cookieHeader)}};

            class MockElement {
              constructor(tagName, id = '') {
                this.tagName = tagName.toUpperCase();
                this.id = id;
                this.className = '';
                this.textContent = '';
                this._value = '';
                this.checked = false;
                this.disabled = false;
                this.style = { opacity: '1' };
                this.children = [];
                this._listeners = new Map();
                this._attrs = new Map();
                const self = this;
                this.classList = {
                  add(...tokens) {
                    const set = new Set(self.className.split(/\s+/).filter(Boolean));
                    for (const t of tokens) set.add(t);
                    self.className = [...set].join(' ');
                  },
                  remove(...tokens) {
                    const set = new Set(self.className.split(/\s+/).filter(Boolean));
                    for (const t of tokens) set.delete(t);
                    self.className = [...set].join(' ');
                  },
                  toggle(token, force) {
                    const has = self.classList.contains(token);
                    const add = force !== undefined ? Boolean(force) : !has;
                    if (add) self.classList.add(token); else self.classList.remove(token);
                  },
                  contains(token) {
                    return self.className.split(/\s+/).filter(Boolean).includes(token);
                  }
                };
              }
              set innerHTML(val) {
                this._innerHTML = String(val);
                if (val === '') this.children = [];
              }
              get innerHTML() { return this._innerHTML || ''; }
              get value() {
                if (this.tagName === 'SELECT') {
                  if (this.children.some(c => c.value === this._value)) return this._value;
                  return this.children.length > 0 ? this.children[0].value : '';
                }
                return this._value;
              }
              set value(v) { this._value = String(v ?? ''); }
              appendChild(child) {
                this.children.push(child);
                if (this.tagName === 'SELECT' && this.children.length === 1 && this._value === '') {
                  this._value = child.value;
                }
                return child;
              }
              setAttribute(k, v) { this._attrs.set(k, String(v)); }
              getAttribute(k) { return this._attrs.get(k) ?? null; }
              removeAttribute(k) { this._attrs.delete(k); }
              addEventListener(type, fn) {
                if (!this._listeners.has(type)) this._listeners.set(type, []);
                this._listeners.get(type).push(fn);
              }
              async dispatchAsync(type) {
                const list = this._listeners.get(type) || [];
                const ev = { type, preventDefault() {} };
                for (const fn of list) await fn(ev);
              }
            }

            const elements = new Map();
            function reg(tag, id, init) {
              const el = new MockElement(tag, id);
              if (init) init(el);
              elements.set(id, el);
              return el;
            }

            reg('main', 'main-content', el => el.setAttribute('data-initial-tab', 'ticket-center'));
            const guildSelect = reg('select', 'guild-select', el => {
              const o0 = new MockElement('option'); o0.value = ''; el.appendChild(o0);
              const oA = new MockElement('option'); oA.value = '1001'; oA.setAttribute('data-guild-name', 'Alpha Server'); el.appendChild(oA);
              const oB = new MockElement('option'); oB.value = '2002'; oB.setAttribute('data-guild-name', 'Beta Server'); el.appendChild(oB);
            });
            reg('section', 'guild-settings-panel', el => { el.className = 'hidden'; });
            reg('h1', 'panel-guild-title');
            reg('span', 'unsaved-indicator', el => { el.className = 'badge hidden'; });
            reg('span', 'apply-status-badge');
            reg('span', 'apply-version-label');
            reg('div', 'ui-alert', el => { el.className = 'alert hidden'; });
            reg('div', 'failure-box', el => { el.className = 'alert alert-error hidden'; });
            reg('span', 'applied-summary-text');
            reg('input', 'enabled-true', el => { el.checked = true; });
            reg('input', 'enabled-false');
            reg('div', 'welcome-fields');
            reg('select', 'channel-select');
            reg('textarea', 'welcome-message');
            reg('form', 'welcome-form');
            reg('button', 'save-welcome-btn', el => { el.disabled = true; });
            reg('button', 'reload-guild-btn', el => { el.disabled = true; });

            // Ticket Center elements
            reg('form', 'ticket-settings-form');
            reg('div', 'ticket-alert', el => { el.className = 'alert hidden'; });
            reg('div', 'ticket-failure-box', el => { el.className = 'alert alert-error hidden'; });
            reg('div', 'ticket-bot-perm-box', el => { el.className = 'alert alert-warn hidden'; });
            reg('select', 'ticket-filter-status', el => {
              for (const v of ['active', 'open', 'claimed', 'failed', 'closed', 'all']) {
                const o = new MockElement('option'); o.value = v; el.appendChild(o);
              }
              el.value = 'active';
            });
            reg('select', 'ticket-filter-category');
            reg('tbody', 'ticket-queue-tbody');
            reg('span', 'ticket-count-active');
            reg('span', 'ticket-count-open');
            reg('span', 'ticket-count-claimed');
            reg('span', 'ticket-count-closed');
            reg('button', 'reload-ticket-btn', el => { el.disabled = true; });
            reg('button', 'reload-ticket-form-btn', el => { el.disabled = true; });
            reg('select', 'ticket-locale-select', el => {
              for (const v of ['zh-TW', 'en-US', 'ja']) {
                const o = new MockElement('option'); o.value = v; el.appendChild(o);
              }
              el.value = 'zh-TW';
            });
            reg('input', 'ticket-title-input');
            reg('span', 'ticket-title-count');
            reg('textarea', 'ticket-desc-input');
            reg('span', 'ticket-desc-count');
            reg('select', 'ticket-panel-channel-select');
            reg('select', 'ticket-open-category-select');
            reg('select', 'ticket-archive-category-select');
            reg('div', 'ticket-roles-list');
            reg('span', 'ticket-roles-count');
            reg('button', 'ticket-clear-roles-btn', el => { el.disabled = true; });
            reg('div', 'ticket-categories-editor');
            reg('button', 'ticket-add-cat-btn', el => { el.disabled = true; });
            reg('button', 'save-ticket-settings-btn', el => { el.disabled = true; });
            reg('button', 'publish-ticket-panel-btn', el => { el.disabled = true; });
            reg('button', 'retry-ticket-publish-btn', el => { el.disabled = true; });
            reg('div', 'ticket-retry-wrap', el => { el.className = 'hidden'; });
            reg('span', 'ticket-publish-badge');
            reg('dd', 'ticket-settings-ver-val');
            reg('dd', 'ticket-publish-ver-val');
            reg('dd', 'ticket-panel-ch-val');
            reg('dd', 'ticket-published-link-val');
            reg('dd', 'ticket-updated-at-val');
            reg('p', 'ticket-publish-next-step');

            const csrfMeta = new MockElement('meta');
            csrfMeta.setAttribute('content', csrfTokenValue);

            globalThis.document = {
              documentElement: new MockElement('html'),
              getElementById(id) { return elements.get(id) ?? null; },
              querySelector(sel) { return sel === 'meta[name="csrf-token"]' ? csrfMeta : null; },
              createElement(tag) { return new MockElement(tag); }
            };

            let holdTicketA = null;
            let resolveTicketA = null;
            let startedTicketA = null;
            const ticketAReady = new Promise(r => { startedTicketA = r; });
            holdTicketA = new Promise(r => { resolveTicketA = r; });
            let failNextBRead = true;
            const mutations = [];

            const realFetch = globalThis.fetch;
            globalThis.fetch = async function (input, init = {}) {
              const relUrl = String(input);
              const method = (init.method || 'GET').toUpperCase();
              const headers = Object.assign({}, init.headers || {}, {
                'X-Test-User-Id': authUserId,
                'Cookie': cookieHeader
              });

              if (method !== 'GET') {
                mutations.push({ method, url: relUrl, body: init.body ? JSON.parse(init.body) : null });
                return await realFetch(baseUrl + relUrl, { method, headers, body: init.body });
              }

              if (relUrl.includes('/2002/tickets') && failNextBRead) {
                failNextBRead = false;
                return { ok: false, status: 503, async json() { return { error: 'Simulated 503' }; } };
              }

              const resp = await realFetch(baseUrl + relUrl, { method, headers });
              const text = await resp.text();

              if (relUrl.includes('/1001/tickets') && holdTicketA) {
                startedTicketA();
                await holdTicketA;
                holdTicketA = null;
              }

              return { ok: resp.ok, status: resp.status, async json() { return JSON.parse(text); } };
            };

            const realSetInterval = globalThis.setInterval;
            globalThis.setInterval = (fn, ms) => {
              const t = realSetInterval(fn, ms);
              if (t && typeof t.unref === 'function') t.unref();
              return t;
            };

            {{portalScript}}

            async function flush() {
              for (let i = 0; i < 12; i++) await new Promise(r => setTimeout(r, 5));
            }
            function assert(c, m) {
              if (!c) { console.error('TICKET_UI_FAIL: ' + m); process.exit(1); }
            }

            // 1. Select Guild A (1001), then rapidly switch to Guild B (2002) while A's /tickets response is held
            guildSelect.value = '1001';
            guildSelect.dispatchAsync('change');
            await ticketAReady;
            assert(elements.get('save-ticket-settings-btn').disabled === true, 'Save disabled while loading');

            guildSelect.value = '2002';
            guildSelect.dispatchAsync('change');
            await flush();

            // First B read simulated 503 -> shows 讀取失敗 and keeps Save & Publish disabled
            assert(elements.get('ticket-publish-badge').textContent === '讀取失敗', '503 shows 讀取失敗');
            assert(elements.get('save-ticket-settings-btn').disabled === true, 'Save disabled on 503');

            // Click Reload on Ticket Center -> recovers Guild B (showing Beta Support ticket #0001)
            await elements.get('reload-ticket-btn').dispatchAsync('click');
            await flush();
            assert(elements.get('ticket-queue-tbody').innerHTML.includes('Beta Support'), 'Queue shows Guild B ticket');
            assert(elements.get('save-ticket-settings-btn').disabled === false, 'Save enabled after B loads');
            assert(elements.get('publish-ticket-panel-btn').disabled === true, 'Publish disabled before B is configured');

            // 2. Now release Guild A's stale response -> MUST NOT overwrite Guild B's queue or settings!
            resolveTicketA();
            await flush();
            assert(!elements.get('ticket-queue-tbody').innerHTML.includes('StaffOne'), 'Stale Guild A ticket queue ignored');
            assert(elements.get('ticket-queue-tbody').innerHTML.includes('Beta Support'), 'Guild B ticket queue preserved');
            assert(elements.get('ticket-title-input').value === '', 'Stale Guild A title did not overwrite Guild B form');

            // 3. Configure Guild B settings, Save (PUT /2002/tickets/settings), then Publish (POST /2002/tickets/publish)
            elements.get('ticket-title-input').value = 'Beta Support Desk';
            elements.get('ticket-panel-channel-select').value = '2201';
            elements.get('ticket-open-category-select').value = '4201';
            elements.get('ticket-archive-category-select').value = '4202';
            const roleCb = elements.get('ticket-roles-list').children[0]._checkbox;
            roleCb.checked = true;
            await roleCb.dispatchAsync('change');

            await elements.get('ticket-settings-form').dispatchAsync('submit');
            await flush();
            assert(mutations.length === 1 && mutations[0].url === '/api/guilds/2002/tickets/settings', 'PUT targeted Guild B 2002');
            assert(elements.get('publish-ticket-panel-btn').disabled === false, 'Publish button enabled after saving Guild B settings');

            await elements.get('publish-ticket-panel-btn').dispatchAsync('click');
            await flush();
            assert(mutations.length === 2 && mutations[1].url === '/api/guilds/2002/tickets/publish', 'POST publish targeted Guild B 2002');
            assert(elements.get('ticket-publish-badge').textContent === '待處理', 'Badge transitions to 待處理 after publish request');

            console.log('TICKET_UI_RACE_OK');
            process.exit(0);
            """;

        var psi = new ProcessStartInfo("node", "--input-type=module -")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        await proc.StandardInput.WriteAsync(ticketRaceJs);
        proc.StandardInput.Close();
        var outStr = await proc.StandardOutput.ReadToEndAsync();
        var errStr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert(proc.ExitCode == 0 && outStr.Contains("TICKET_UI_RACE_OK", StringComparison.Ordinal),
            $"Ticket Center JS race test failed (exit={proc.ExitCode}): {errStr} {outStr}");
    }

    private sealed class InMemoryPostgRestHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, MutableRow> _welcomeRows = new(StringComparer.Ordinal);
        private readonly Dictionary<string, MutableMsgLogRow> _msgLogRows = new(StringComparer.Ordinal);
        private readonly Dictionary<string, MutableTicketSettingsRow> _ticketSettingsRows = new(StringComparer.Ordinal);
        private readonly List<MutableTicketRow> _ticketRows = [];
        private readonly List<JsonElement> _failureRows = [];

        public int RawWelcomeTableUpsertCount { get; private set; }
        public int SawAuthorizationHeaderCount { get; private set; }
        public string ExpectedApiKey { get; set; } = "dddddddddddd";
        public Func<HttpRequestMessage, HttpResponseMessage?>? FaultInjector { get; set; }
        public bool SimulateRecovered { get; set; }

        private sealed class MutableRow
        {
            public string GuildId { get; set; } = string.Empty;
            public long NextVersion { get; set; } = 1;
            public long? AppliedVersion { get; set; }
            public bool? AppliedEnabled { get; set; }
            public string? AppliedChannelId { get; set; }
            public string? AppliedWelcomeMessage { get; set; }
            public DateTimeOffset? AppliedUpdatedAt { get; set; }
            public string? AppliedUpdatedBy { get; set; }
            public string MemberRemoveChannel { get; set; } = string.Empty;
            public long RemoveChannelVersion { get; set; }
            public long? LatestVersion { get; set; }
            public bool? LatestEnabled { get; set; }
            public string? LatestChannelId { get; set; }
            public string? LatestWelcomeMessage { get; set; }
            public string? LatestStatus { get; set; }
            public string? LatestFailureReason { get; set; }
            public DateTimeOffset? LatestUpdatedAt { get; set; }
            public string? LatestUpdatedBy { get; set; }
            public long LeaveNextVersion { get; set; } = 1;
            public long? LeaveAppliedVersion { get; set; }
            public bool? LeaveAppliedEnabled { get; set; }
            public string? LeaveAppliedChannelId { get; set; }
            public DateTimeOffset? LeaveAppliedUpdatedAt { get; set; }
            public string? LeaveAppliedUpdatedBy { get; set; }
            public long? LeaveLatestVersion { get; set; }
            public bool? LeaveLatestEnabled { get; set; }
            public string? LeaveLatestChannelId { get; set; }
            public string? LeaveLatestStatus { get; set; }
            public string? LeaveLatestFailureReason { get; set; }
            public DateTimeOffset? LeaveLatestUpdatedAt { get; set; }
            public string? LeaveLatestUpdatedBy { get; set; }
            public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        }

        private sealed class MutableTicketSettingsRow
        {
            public string GuildId { get; set; } = string.Empty;
            public string PanelLocale { get; set; } = "zh-TW";
            public string PanelTitle { get; set; } = string.Empty;
            public string PanelDescription { get; set; } = string.Empty;
            public string PanelChannelId { get; set; } = string.Empty;
            public string OpenCategoryId { get; set; } = string.Empty;
            public string ArchiveCategoryId { get; set; } = string.Empty;
            public List<string> SupportRoleIds { get; set; } = [];
            public List<TicketCategoryDto> Categories { get; set; } = [];
            public long SettingsVersion { get; set; }
            public DateTimeOffset SettingsUpdatedAt { get; set; } = DateTimeOffset.UtcNow;
            public string SettingsUpdatedBy { get; set; } = string.Empty;
            public long NextPublishVersion { get; set; } = 1;
            public long? PublishVersion { get; set; }
            public string? PublishStatus { get; set; }
            public string? PublishFailureReason { get; set; }
            public DateTimeOffset? PublishUpdatedAt { get; set; }
            public string? PublishUpdatedBy { get; set; }
            public string PublishedChannelId { get; set; } = string.Empty;
            public string PublishedMessageId { get; set; } = string.Empty;
            public long? PublishedVersion { get; set; }
            public DateTimeOffset? PublishedAt { get; set; }
            public long NextTicketNumber { get; set; } = 1;
            public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        }

        private sealed class MutableTicketRow
        {
            public long Id { get; set; }
            public string GuildId { get; set; } = string.Empty;
            public long TicketNumber { get; set; }
            public string RequesterUserId { get; set; } = string.Empty;
            public string RequesterDisplayName { get; set; } = string.Empty;
            public string CategoryId { get; set; } = string.Empty;
            public string CategoryName { get; set; } = string.Empty;
            public string Status { get; set; } = "Open";
            public string ChannelId { get; set; } = string.Empty;
            public string ControlMessageId { get; set; } = string.Empty;
            public bool ChannelExists { get; set; } = true;
            public string? ClaimedByUserId { get; set; }
            public string? ClaimedByDisplayName { get; set; }
            public DateTimeOffset? ClaimedAt { get; set; }
            public string? ClosedByUserId { get; set; }
            public string? ClosedByDisplayName { get; set; }
            public DateTimeOffset? ClosedAt { get; set; }
            public string? LastError { get; set; }
            public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
            public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        }

        private sealed class MutableMsgLogRow
        {
            public string GuildId { get; set; } = string.Empty;
            public long NextVersion { get; set; } = 1;
            public long? AppliedVersion { get; set; }
            public string AppliedEditChannelId { get; set; } = string.Empty;
            public string AppliedDeleteChannelId { get; set; } = string.Empty;
            public List<string> AppliedIgnoredChannelIds { get; set; } = [];
            public DateTimeOffset? AppliedUpdatedAt { get; set; }
            public string? AppliedUpdatedBy { get; set; }
            public long? LatestVersion { get; set; }
            public string? LatestEditChannelId { get; set; }
            public string? LatestDeleteChannelId { get; set; }
            public List<string>? LatestIgnoredChannelIds { get; set; }
            public string? LatestStatus { get; set; }
            public string? LatestFailureReason { get; set; }
            public DateTimeOffset? LatestUpdatedAt { get; set; }
            public string? LatestUpdatedBy { get; set; }
            public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        }

        private static readonly JsonSerializerOptions SnakeOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;

            if (!request.Headers.TryGetValues("apikey", out var apiKeyVals))
            {
                return JsonResponse(HttpStatusCode.Unauthorized, """{"code":"PGRST301","message":"No API key found in request"}""");
            }

            var providedApiKey = apiKeyVals.FirstOrDefault() ?? string.Empty;
            if (!string.Equals(providedApiKey, ExpectedApiKey, StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.Unauthorized, """{"code":"PGRST301","message":"Invalid API key"}""");
            }

            if (request.Headers.Authorization is not null)
            {
                SawAuthorizationHeaderCount++;
            }

            if (ExpectedApiKey.StartsWith("sb_", StringComparison.OrdinalIgnoreCase))
            {
                // Real Supabase API Gateway rule: opaque sb_secret_ keys are NOT JWTs; passing them in Authorization: Bearer fails with 401!
                if (request.Headers.Authorization is not null)
                {
                    return JsonResponse(HttpStatusCode.Unauthorized, """{"code":"PGRST301","message":"JWSError JWSInvalidCompact"}""");
                }
            }
            else if (request.Headers.Authorization?.Scheme != "Bearer" ||
                     !string.Equals(request.Headers.Authorization.Parameter, ExpectedApiKey, StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.Unauthorized, """{"code":"PGRST301","message":"Missing or invalid Bearer JWT"}""");
            }

            if (FaultInjector is not null)
            {
                var injected = FaultInjector(request);
                if (injected is not null)
                {
                    return injected;
                }
            }

            if (path == "/rest/v1/welcome_guild_settings")
            {
                if (request.Method == HttpMethod.Get)
                {
                    lock (_gate)
                    {
                        var m = Regex.Match(uri.Query, @"guild_id=eq\.([^&]+)");
                        if (m.Success)
                        {
                            var gid = Uri.UnescapeDataString(m.Groups[1].Value);
                            var arr = _welcomeRows.TryGetValue(gid, out var row) ? new[] { row } : [];
                            return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(arr, SnakeOpts));
                        }

                        return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(_welcomeRows.Values.ToArray(), SnakeOpts));
                    }
                }

                if (request.Method == HttpMethod.Post)
                {
                    RawWelcomeTableUpsertCount++;
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                }
            }

            if (path == "/rest/v1/guild_message_log_settings" && request.Method == HttpMethod.Get)
            {
                lock (_gate)
                {
                    var m = Regex.Match(uri.Query, @"guild_id=eq\.([^&]+)");
                    if (m.Success)
                    {
                        var gid = Uri.UnescapeDataString(m.Groups[1].Value);
                        var arr = _msgLogRows.TryGetValue(gid, out var row) ? new[] { row } : [];
                        return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(arr, SnakeOpts));
                    }

                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(_msgLogRows.Values.ToArray(), SnakeOpts));
                }
            }

            if (path == "/rest/v1/guild_ticket_settings" && request.Method == HttpMethod.Get)
            {
                lock (_gate)
                {
                    var m = Regex.Match(uri.Query, @"guild_id=eq\.([^&]+)");
                    if (m.Success)
                    {
                        var gid = Uri.UnescapeDataString(m.Groups[1].Value);
                        var arr = _ticketSettingsRows.TryGetValue(gid, out var row) ? new[] { row } : [];
                        return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(arr, SnakeOpts));
                    }

                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(_ticketSettingsRows.Values.ToArray(), SnakeOpts));
                }
            }

            if (path == "/rest/v1/guild_tickets" && request.Method == HttpMethod.Get)
            {
                lock (_gate)
                {
                    IEnumerable<MutableTicketRow> q = _ticketRows;
                    var mId = Regex.Match(uri.Query, @"(?:^|&)id=eq\.(\d+)");
                    if (mId.Success && long.TryParse(mId.Groups[1].Value, out var tid))
                    {
                        q = q.Where(t => t.Id == tid);
                    }
                    var mGid = Regex.Match(uri.Query, @"guild_id=eq\.([^&]+)");
                    if (mGid.Success)
                    {
                        var gid = Uri.UnescapeDataString(mGid.Groups[1].Value);
                        q = q.Where(t => t.GuildId == gid);
                    }
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(q.OrderByDescending(t => t.TicketNumber).ToArray(), SnakeOpts));
                }
            }

            if (path.StartsWith("/rest/v1/rpc/", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                var fn = path["/rest/v1/rpc/".Length..];
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                var args = doc.RootElement;

                lock (_gate)
                {
                    return ExecuteRpcLocked(fn, args);
                }
            }

            if (path == "/rest/v1/welcome_apply_failures")
            {
                if (request.Method == HttpMethod.Post)
                {
                    var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                    using var doc = JsonDocument.Parse(body);
                    lock (_gate)
                    {
                        _failureRows.Insert(0, doc.RootElement.Clone());
                    }
                    return new HttpResponseMessage(HttpStatusCode.Created);
                }

                if (request.Method == HttpMethod.Get)
                {
                    lock (_gate)
                    {
                        return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(_failureRows.ToArray()));
                    }
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private HttpResponseMessage ExecuteRpcLocked(string fn, JsonElement args)
        {
            var now = DateTimeOffset.UtcNow;

            MutableRow EnsureRow(string gid)
            {
                if (!_welcomeRows.TryGetValue(gid, out var r))
                {
                    r = new MutableRow { GuildId = gid, NextVersion = 1, LeaveNextVersion = 1, UpdatedAt = now };
                    _welcomeRows[gid] = r;
                }
                return r;
            }

            MutableMsgLogRow EnsureMsgRow(string gid)
            {
                if (!_msgLogRows.TryGetValue(gid, out var r))
                {
                    r = new MutableMsgLogRow { GuildId = gid, NextVersion = 1, UpdatedAt = now };
                    _msgLogRows[gid] = r;
                }
                return r;
            }

            switch (fn)
            {
                case "set_guild_remove_channel":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var rem = (args.GetProperty("p_remove_channel_id").GetString() ?? string.Empty).Trim();
                    var row = EnsureRow(gid);
                    if (row.LeaveLatestStatus == "Pending")
                    {
                        return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                    }
                    var lver = Math.Max(row.LeaveNextVersion, Math.Max((row.LeaveLatestVersion ?? 0L) + 1, (row.LeaveAppliedVersion ?? 0L) + 1));
                    var enabled = !string.IsNullOrEmpty(rem);
                    row.MemberRemoveChannel = rem;
                    row.RemoveChannelVersion += 1;
                    row.LeaveNextVersion = lver + 1;
                    row.LeaveAppliedVersion = lver;
                    row.LeaveAppliedEnabled = enabled;
                    row.LeaveAppliedChannelId = rem;
                    row.LeaveAppliedUpdatedAt = now;
                    row.LeaveAppliedUpdatedBy = "discord-slash";
                    row.LeaveLatestVersion = lver;
                    row.LeaveLatestEnabled = enabled;
                    row.LeaveLatestChannelId = rem;
                    row.LeaveLatestStatus = "Applied";
                    row.LeaveLatestFailureReason = null;
                    row.LeaveLatestUpdatedAt = now;
                    row.LeaveLatestUpdatedBy = "discord-slash";
                    row.UpdatedAt = now;
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                }

                case "save_pending_leave_setting":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var enabled = args.GetProperty("p_enabled").GetBoolean();
                    var ch = enabled ? (args.GetProperty("p_channel_id").GetString() ?? string.Empty).Trim() : string.Empty;
                    var by = args.GetProperty("p_updated_by").GetString() ?? string.Empty;

                    var row = EnsureRow(gid);
                    var ver = Math.Max(row.LeaveNextVersion, Math.Max((row.LeaveLatestVersion ?? 0L) + 1, (row.LeaveAppliedVersion ?? 0L) + 1));
                    row.LeaveNextVersion = ver + 1;
                    row.LeaveLatestVersion = ver;
                    row.LeaveLatestEnabled = enabled;
                    row.LeaveLatestChannelId = ch;
                    row.LeaveLatestStatus = "Pending";
                    row.LeaveLatestFailureReason = null;
                    row.LeaveLatestUpdatedAt = now;
                    row.LeaveLatestUpdatedBy = by;
                    row.UpdatedAt = now;
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                }

                case "ack_leave_setting_version":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var ver = args.GetProperty("p_version").GetInt64();
                    var ok = args.GetProperty("p_success").GetBoolean();
                    var reason = args.TryGetProperty("p_reason", out var rp) && rp.ValueKind == JsonValueKind.String
                        ? rp.GetString()
                        : null;

                    if (!_welcomeRows.TryGetValue(gid, out var row) ||
                        row.LeaveLatestVersion != ver ||
                        row.LeaveLatestStatus != "Pending")
                    {
                        return JsonResponse(HttpStatusCode.OK, "false");
                    }

                    if (ok)
                    {
                        var activeCh = (row.LeaveLatestEnabled ?? false) ? (row.LeaveLatestChannelId ?? string.Empty) : string.Empty;
                        row.LeaveLatestStatus = "Applied";
                        row.LeaveLatestFailureReason = null;
                        row.LeaveLatestUpdatedAt = now;
                        row.LeaveAppliedVersion = row.LeaveLatestVersion;
                        row.LeaveAppliedEnabled = row.LeaveLatestEnabled ?? false;
                        row.LeaveAppliedChannelId = activeCh;
                        row.LeaveAppliedUpdatedAt = now;
                        row.LeaveAppliedUpdatedBy = row.LeaveLatestUpdatedBy;
                        row.MemberRemoveChannel = activeCh;
                        row.RemoveChannelVersion += 1;
                        row.UpdatedAt = now;
                    }
                    else
                    {
                        row.LeaveLatestStatus = "Failed";
                        row.LeaveLatestFailureReason = string.IsNullOrWhiteSpace(reason) ? "Bot 套用離開通知設定時回報未知錯誤" : reason.Trim();
                        row.LeaveLatestUpdatedAt = now;
                        row.UpdatedAt = now;
                    }

                    return JsonResponse(HttpStatusCode.OK, "true");
                }

                case "seed_guild_message_log_if_absent":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var editCh = (args.GetProperty("p_edit_channel_id").GetString() ?? string.Empty).Trim();
                    var delCh = (args.GetProperty("p_delete_channel_id").GetString() ?? string.Empty).Trim();
                    var ign = args.TryGetProperty("p_ignored_channel_ids", out var ip) && ip.ValueKind == JsonValueKind.Array
                        ? ChannelListNormalizer.Normalize(ip.EnumerateArray().Select(e => e.GetString() ?? string.Empty))
                        : [];
                    var ver = Math.Max(1L, args.TryGetProperty("p_version", out var vp) && vp.ValueKind == JsonValueKind.Number ? vp.GetInt64() : 1L);
                    var by = args.TryGetProperty("p_updated_by", out var bp) && bp.ValueKind == JsonValueKind.String ? (bp.GetString() ?? "bot-seed") : "bot-seed";

                    var row = EnsureMsgRow(gid);
                    if (row.AppliedVersion is null && row.LatestVersion is null)
                    {
                        row.NextVersion = Math.Max(row.NextVersion, ver + 1);
                        row.AppliedVersion = ver;
                        row.AppliedEditChannelId = editCh;
                        row.AppliedDeleteChannelId = delCh;
                        row.AppliedIgnoredChannelIds = ign;
                        row.AppliedUpdatedAt = now;
                        row.AppliedUpdatedBy = by;
                        row.LatestVersion = ver;
                        row.LatestEditChannelId = editCh;
                        row.LatestDeleteChannelId = delCh;
                        row.LatestIgnoredChannelIds = [..ign];
                        row.LatestStatus = "Applied";
                        row.LatestFailureReason = null;
                        row.LatestUpdatedAt = now;
                        row.LatestUpdatedBy = by;
                        row.UpdatedAt = now;
                    }
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                }

                case "save_pending_message_log_setting":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var editCh = (args.GetProperty("p_edit_channel_id").GetString() ?? string.Empty).Trim();
                    var delCh = (args.GetProperty("p_delete_channel_id").GetString() ?? string.Empty).Trim();
                    var ign = args.TryGetProperty("p_ignored_channel_ids", out var ip) && ip.ValueKind == JsonValueKind.Array
                        ? ChannelListNormalizer.Normalize(ip.EnumerateArray().Select(e => e.GetString() ?? string.Empty))
                        : [];
                    var by = args.GetProperty("p_updated_by").GetString() ?? string.Empty;

                    var row = EnsureMsgRow(gid);
                    var ver = Math.Max(row.NextVersion, Math.Max((row.LatestVersion ?? 0L) + 1, (row.AppliedVersion ?? 0L) + 1));
                    row.NextVersion = ver + 1;
                    row.LatestVersion = ver;
                    row.LatestEditChannelId = editCh;
                    row.LatestDeleteChannelId = delCh;
                    row.LatestIgnoredChannelIds = ign;
                    row.LatestStatus = "Pending";
                    row.LatestFailureReason = null;
                    row.LatestUpdatedAt = now;
                    row.LatestUpdatedBy = by;
                    row.UpdatedAt = now;
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                }

                case "ack_message_log_setting_version":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var ver = args.GetProperty("p_version").GetInt64();
                    var ok = args.GetProperty("p_success").GetBoolean();
                    var reason = args.TryGetProperty("p_reason", out var rp) && rp.ValueKind == JsonValueKind.String
                        ? rp.GetString()
                        : null;

                    if (!_msgLogRows.TryGetValue(gid, out var row) ||
                        row.LatestVersion != ver ||
                        row.LatestStatus != "Pending")
                    {
                        return JsonResponse(HttpStatusCode.OK, "false");
                    }

                    if (ok)
                    {
                        row.LatestStatus = "Applied";
                        row.LatestFailureReason = null;
                        row.LatestUpdatedAt = now;
                        row.AppliedVersion = row.LatestVersion;
                        row.AppliedEditChannelId = row.LatestEditChannelId ?? string.Empty;
                        row.AppliedDeleteChannelId = row.LatestDeleteChannelId ?? string.Empty;
                        row.AppliedIgnoredChannelIds = ChannelListNormalizer.Normalize(row.LatestIgnoredChannelIds);
                        row.AppliedUpdatedAt = now;
                        row.AppliedUpdatedBy = row.LatestUpdatedBy;
                        row.UpdatedAt = now;
                    }
                    else
                    {
                        row.LatestStatus = "Failed";
                        row.LatestFailureReason = string.IsNullOrWhiteSpace(reason) ? "Bot 套用訊息紀錄設定時回報未知錯誤" : reason.Trim();
                        row.LatestUpdatedAt = now;
                        row.UpdatedAt = now;
                    }

                    return JsonResponse(HttpStatusCode.OK, "true");
                }

                case "save_pending_welcome_setting":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var enabled = args.GetProperty("p_enabled").GetBoolean();
                    var ch = enabled ? (args.GetProperty("p_channel_id").GetString() ?? string.Empty).Trim() : string.Empty;
                    var rawMsg = (args.GetProperty("p_welcome_message").GetString() ?? string.Empty).Trim();
                    var by = args.GetProperty("p_updated_by").GetString() ?? string.Empty;

                    var row = EnsureRow(gid);
                    var ver = Math.Max(row.NextVersion, Math.Max((row.LatestVersion ?? 0L) + 1, (row.AppliedVersion ?? 0L) + 1));
                    var msg = !string.IsNullOrEmpty(rawMsg)
                        ? rawMsg
                        : (!string.IsNullOrWhiteSpace(row.AppliedWelcomeMessage) ? row.AppliedWelcomeMessage! : "Welcome {user}!");

                    row.NextVersion = ver + 1;
                    row.LatestVersion = ver;
                    row.LatestEnabled = enabled;
                    row.LatestChannelId = ch;
                    row.LatestWelcomeMessage = msg;
                    row.LatestStatus = "Pending";
                    row.LatestFailureReason = null;
                    row.LatestUpdatedAt = now;
                    row.LatestUpdatedBy = by;
                    row.UpdatedAt = now;

                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                }

                case "ack_welcome_setting_version":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var ver = args.GetProperty("p_version").GetInt64();
                    var ok = args.GetProperty("p_success").GetBoolean();
                    var reason = args.TryGetProperty("p_reason", out var rp) && rp.ValueKind == JsonValueKind.String
                        ? rp.GetString()
                        : null;

                    if (!_welcomeRows.TryGetValue(gid, out var row) ||
                        row.LatestVersion != ver ||
                        row.LatestStatus != "Pending")
                    {
                        return JsonResponse(HttpStatusCode.OK, "false");
                    }

                    if (ok)
                    {
                        row.LatestStatus = "Applied";
                        row.LatestFailureReason = null;
                        row.LatestUpdatedAt = now;
                        row.AppliedVersion = row.LatestVersion;
                        row.AppliedEnabled = row.LatestEnabled;
                        row.AppliedChannelId = row.LatestChannelId;
                        row.AppliedWelcomeMessage = row.LatestWelcomeMessage;
                        row.AppliedUpdatedAt = now;
                        row.AppliedUpdatedBy = row.LatestUpdatedBy;
                        row.UpdatedAt = now;
                    }
                    else
                    {
                        row.LatestStatus = "Failed";
                        row.LatestFailureReason = string.IsNullOrWhiteSpace(reason) ? "Bot 套用設定時回報未知錯誤" : reason.Trim();
                        row.LatestUpdatedAt = now;
                        row.UpdatedAt = now;
                    }

                    return JsonResponse(HttpStatusCode.OK, "true");
                }

                case "seed_guild_welcome_if_absent":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var enabled = args.GetProperty("p_enabled").GetBoolean();
                    var ch = enabled ? (args.GetProperty("p_channel_id").GetString() ?? string.Empty).Trim() : string.Empty;
                    var rem = (args.GetProperty("p_remove_channel_id").GetString() ?? string.Empty).Trim();
                    var rawMsg = (args.GetProperty("p_welcome_message").GetString() ?? string.Empty).Trim();
                    var ver = Math.Max(1L, args.TryGetProperty("p_version", out var vp) && vp.ValueKind == JsonValueKind.Number ? vp.GetInt64() : 1L);
                    var by = args.TryGetProperty("p_updated_by", out var bp) && bp.ValueKind == JsonValueKind.String ? (bp.GetString() ?? "bot-seed") : "bot-seed";
                    var msg = string.IsNullOrEmpty(rawMsg) ? "Welcome {user}!" : rawMsg;

                    var row = EnsureRow(gid);
                    if (row.AppliedVersion is null && row.LatestVersion is null)
                    {
                        row.NextVersion = Math.Max(row.NextVersion, ver + 1);
                        row.AppliedVersion = ver;
                        row.AppliedEnabled = enabled;
                        row.AppliedChannelId = ch;
                        row.AppliedWelcomeMessage = msg;
                        row.AppliedUpdatedAt = now;
                        row.AppliedUpdatedBy = by;
                        if (string.IsNullOrWhiteSpace(row.MemberRemoveChannel) && !string.IsNullOrEmpty(rem))
                        {
                            row.MemberRemoveChannel = rem;
                        }
                        row.LatestVersion = ver;
                        row.LatestEnabled = enabled;
                        row.LatestChannelId = ch;
                        row.LatestWelcomeMessage = msg;
                        row.LatestStatus = "Applied";
                        row.LatestFailureReason = null;
                        row.LatestUpdatedAt = now;
                        row.LatestUpdatedBy = by;
                        row.UpdatedAt = now;
                    }
                    else if (string.IsNullOrWhiteSpace(row.MemberRemoveChannel) && !string.IsNullOrEmpty(rem))
                    {
                        row.MemberRemoveChannel = rem;
                        row.UpdatedAt = now;
                    }

                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                }

                case "apply_slash_join_channel":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var ch = (args.GetProperty("p_channel_id").GetString() ?? string.Empty).Trim();
                    long? expectedBase = args.TryGetProperty("p_expected_base_version", out var ep) && ep.ValueKind == JsonValueKind.Number
                        ? ep.GetInt64()
                        : null;

                    var row = EnsureRow(gid);
                    var highest = Math.Max(row.LatestVersion ?? 0L, row.AppliedVersion ?? 0L);
                    if (row.LatestStatus == "Pending" || (expectedBase.HasValue && highest > expectedBase.Value))
                    {
                        return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                    }

                    var enabled = !string.IsNullOrEmpty(ch);
                    var ver = Math.Max(row.NextVersion, highest + 1);
                    var msg = !string.IsNullOrWhiteSpace(row.AppliedWelcomeMessage) ? row.AppliedWelcomeMessage! : "Welcome {user}!";

                    row.NextVersion = ver + 1;
                    row.AppliedVersion = ver;
                    row.AppliedEnabled = enabled;
                    row.AppliedChannelId = enabled ? ch : string.Empty;
                    row.AppliedWelcomeMessage = msg;
                    row.AppliedUpdatedAt = now;
                    row.AppliedUpdatedBy = "discord-slash";
                    row.LatestVersion = ver;
                    row.LatestEnabled = enabled;
                    row.LatestChannelId = enabled ? ch : string.Empty;
                    row.LatestWelcomeMessage = msg;
                    row.LatestStatus = "Applied";
                    row.LatestFailureReason = null;
                    row.LatestUpdatedAt = now;
                    row.LatestUpdatedBy = "discord-slash";
                    row.UpdatedAt = now;

                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                }

                case "save_guild_ticket_settings":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    if (!_ticketSettingsRows.TryGetValue(gid, out var row))
                    {
                        row = new MutableTicketSettingsRow { GuildId = gid };
                        _ticketSettingsRows[gid] = row;
                    }
                    row.PanelLocale = TicketCategoryListNormalizer.NormalizePanelLocale(args.GetProperty("p_panel_locale").GetString());
                    row.PanelTitle = args.GetProperty("p_panel_title").GetString() ?? string.Empty;
                    row.PanelDescription = args.GetProperty("p_panel_description").GetString() ?? string.Empty;
                    row.PanelChannelId = args.GetProperty("p_panel_channel_id").GetString() ?? string.Empty;
                    row.OpenCategoryId = args.GetProperty("p_open_category_id").GetString() ?? string.Empty;
                    row.ArchiveCategoryId = args.GetProperty("p_archive_category_id").GetString() ?? string.Empty;
                    row.SupportRoleIds = args.TryGetProperty("p_support_role_ids", out var sr) && sr.ValueKind == JsonValueKind.Array
                        ? ChannelListNormalizer.Normalize(sr.EnumerateArray().Select(e => e.GetString() ?? string.Empty))
                        : [];
                    var rawCats = new List<TicketCategoryDto>();
                    if (args.TryGetProperty("p_categories", out var cp) && cp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in cp.EnumerateArray())
                        {
                            rawCats.Add(new TicketCategoryDto
                            {
                                CategoryId = el.TryGetProperty("category_id", out var cid) ? (cid.GetString() ?? string.Empty) : string.Empty,
                                Name = el.TryGetProperty("name", out var nm) ? (nm.GetString() ?? string.Empty) : string.Empty,
                                Description = el.TryGetProperty("description", out var ds) ? (ds.GetString() ?? string.Empty) : string.Empty,
                                Enabled = !el.TryGetProperty("enabled", out var en) || en.GetBoolean()
                            });
                        }
                    }
                    row.Categories = TicketCategoryListNormalizer.Normalize(rawCats);
                    row.SettingsVersion += 1;
                    row.SettingsUpdatedAt = now;
                    row.SettingsUpdatedBy = args.GetProperty("p_updated_by").GetString() ?? string.Empty;
                    row.UpdatedAt = now;
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                }

                case "request_ticket_panel_publish":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    if (!_ticketSettingsRows.TryGetValue(gid, out var row))
                    {
                        return JsonResponse(HttpStatusCode.BadRequest, """{"code":"P0001","message":"Not configured"}""");
                    }
                    var pver = Math.Max(row.NextPublishVersion, Math.Max((row.PublishVersion ?? 0L) + 1L, (row.PublishedVersion ?? 0L) + 1L));
                    row.NextPublishVersion = pver + 1L;
                    row.PublishVersion = pver;
                    row.PublishStatus = "Pending";
                    row.PublishFailureReason = null;
                    row.PublishUpdatedAt = now;
                    row.PublishUpdatedBy = args.GetProperty("p_requested_by").GetString() ?? string.Empty;
                    row.UpdatedAt = now;
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new[] { row }, SnakeOpts));
                }

                case "ack_ticket_panel_publish":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var pver = args.GetProperty("p_publish_version").GetInt64();
                    var ok = args.GetProperty("p_success").GetBoolean();
                    if (!_ticketSettingsRows.TryGetValue(gid, out var row) || row.PublishVersion != pver || row.PublishStatus != "Pending")
                    {
                        return JsonResponse(HttpStatusCode.OK, "false");
                    }
                    if (ok)
                    {
                        row.PublishStatus = "Published";
                        row.PublishFailureReason = null;
                        row.PublishUpdatedAt = now;
                        row.PublishedChannelId = args.GetProperty("p_channel_id").GetString() ?? string.Empty;
                        row.PublishedMessageId = args.GetProperty("p_message_id").GetString() ?? string.Empty;
                        row.PublishedVersion = pver;
                        row.PublishedAt = now;
                    }
                    else
                    {
                        row.PublishStatus = "Failed";
                        row.PublishFailureReason = args.TryGetProperty("p_reason", out var rp) && rp.ValueKind == JsonValueKind.String
                            ? rp.GetString()
                            : "Bot 發布工單面板時回報未知錯誤";
                        row.PublishUpdatedAt = now;
                    }
                    row.UpdatedAt = now;
                    return JsonResponse(HttpStatusCode.OK, "true");
                }

                case "sync_guild_ticket_channel_presence":
                {
                    var gid = args.GetProperty("p_guild_id").GetString()!;
                    var live = args.TryGetProperty("p_live_channel_ids", out var lp) && lp.ValueKind == JsonValueKind.Array
                        ? new HashSet<string>(lp.EnumerateArray().Select(e => e.GetString() ?? string.Empty), StringComparer.Ordinal)
                        : new HashSet<string>(StringComparer.Ordinal);
                    var count = 0;
                    foreach (var t in _ticketRows.Where(x => x.GuildId == gid && !string.IsNullOrEmpty(x.ChannelId)))
                    {
                        var ex = live.Contains(t.ChannelId);
                        if (t.ChannelExists != ex)
                        {
                            t.ChannelExists = ex;
                            t.UpdatedAt = now;
                            count++;
                        }
                    }
                    return JsonResponse(HttpStatusCode.OK, count.ToString());
                }

                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json) =>
            new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class MinimalHostEnv(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = null!;
        public string WebRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = root;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class MockDiscordApiHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string? json = path switch
            {
                "/api/v10/users/@me" => """{"id":"888","username":"SuDo_bot"}""",
                "/api/v10/guilds/5000" => """
                    {
                      "id": "5000",
                      "name": "Test Guild",
                      "owner_id": "101",
                      "roles": [
                        { "id": "5000", "permissions": "3072" },
                        { "id": "701", "permissions": "8" },
                        { "id": "702", "permissions": "0" }
                      ]
                    }
                    """,
                "/api/v10/guilds/5000/members/102" => """{"roles":["701"]}""",
                "/api/v10/guilds/5000/members/103" => """{"roles":["702"]}""",
                "/api/v10/guilds/5000/members/888" => """{"roles":["702"]}""",
                "/api/v10/guilds/5000/channels" => """
                    [
                      { "id": "6001", "name": "general", "type": 0, "permission_overwrites": [] },
                      {
                        "id": "6002",
                        "name": "locked",
                        "type": 0,
                        "permission_overwrites": [
                          { "id": "5000", "type": 0, "allow": "0", "deny": "2048" }
                        ]
                      },
                      {
                        "id": "6003",
                        "name": "bot-allowed",
                        "type": 0,
                        "permission_overwrites": [
                          { "id": "5000", "type": 0, "allow": "0", "deny": "2048" },
                          { "id": "702", "type": 0, "allow": "2048", "deny": "0" }
                        ]
                      },
                      { "id": "6004", "name": "voice-room", "type": 2, "permission_overwrites": [] }
                    ]
                    """,
                _ => null
            };

            if (json is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
