using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public sealed record UserAuthContext(
    bool IsAuthenticated,
    string UserId,
    string Username,
    string? AccessToken);

public sealed record GuildAccessCheckResult(
    bool Allowed,
    string GuildId,
    string GuildName,
    string? DenialReason);

public sealed record ChannelValidationResult(
    bool Valid,
    string? ErrorMessage);

public sealed record GuildTicketResourcesSnapshot(
    IReadOnlyList<GuildChannelInfo> Channels,
    IReadOnlyList<GuildCategoryInfo> Categories,
    IReadOnlyList<GuildRoleInfo> Roles,
    GuildBotPermissionsInfo? BotPermissions);

public interface IDiscordPermissionService
{
    bool IsBotOwner(string? userId);

    Task<IReadOnlyList<ManageableGuildDto>> GetManageableGuildsAsync(
        UserAuthContext user,
        CancellationToken ct = default);

    Task<GuildAccessCheckResult> CheckGuildManageAccessAsync(
        UserAuthContext user,
        string guildId,
        CancellationToken ct = default);

    Task<IReadOnlyList<GuildChannelInfo>?> TryGetLiveGuildChannelsAsync(
        string guildId,
        CancellationToken ct = default);

    Task<ChannelValidationResult> ValidateWelcomeChannelAsync(
        string guildId,
        string channelId,
        CancellationToken ct = default);

    Task<ChannelValidationResult> ValidateGuildTextChannelBelongsToGuildAsync(
        string guildId,
        string channelId,
        CancellationToken ct = default);

    Task<GuildTicketResourcesSnapshot?> TryGetLiveGuildTicketResourcesAsync(
        string guildId,
        CancellationToken ct = default);

    Task<ChannelValidationResult> ValidateTicketSettingsAsync(
        string guildId,
        SaveTicketSettingsRequest request,
        bool requireReadyForPublish,
        CancellationToken ct = default);
}

public sealed class DiscordApiPermissionService : IDiscordPermissionService
{
    private const ulong PermissionAdministrator = 1UL << 3;   // 0x8
    private const ulong PermissionManageChannels = 1UL << 4;  // 0x10
    private const ulong PermissionViewChannel = 1UL << 10;    // 0x400
    private const ulong PermissionSendMessages = 1UL << 11;   // 0x800
    private const ulong PermissionReadHistory = 1UL << 16;
    private const ulong PermissionEmbedLinks = 1UL << 14;     // 0x4000
    private const ulong PermissionManageRoles = 1UL << 28;    // 0x10000000
    private const int ChannelTypeGuildText = 0;
    private const int ChannelTypeGuildCategory = 4;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly PortalStateStore _stateStore;
    private readonly DiscordOptions _options;
    private readonly ILogger<DiscordApiPermissionService> _logger;

    public DiscordApiPermissionService(
        IHttpClientFactory httpClientFactory,
        PortalStateStore stateStore,
        IOptions<DiscordOptions> options,
        ILogger<DiscordApiPermissionService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _stateStore = stateStore;
        _options = options.Value;
        _logger = logger;
    }

    public bool IsBotOwner(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(_options.OwnerId))
        {
            return false;
        }

        return string.Equals(userId.Trim(), _options.OwnerId.Trim(), StringComparison.Ordinal);
    }

    public async Task<IReadOnlyList<ManageableGuildDto>> GetManageableGuildsAsync(
        UserAuthContext user,
        CancellationToken ct = default)
    {
        if (!user.IsAuthenticated || string.IsNullOrWhiteSpace(user.UserId))
        {
            return [];
        }

        // Candidate guilds where SuDo_bot is installed
        var botGuilds = await GetInstalledBotGuildsAsync(ct);
        if (botGuilds.Count == 0)
        {
            return [];
        }

        // If we do not have BotToken configured, fall back to OAuth /users/@me/guilds intersected with synced bot guilds
        if (string.IsNullOrWhiteSpace(_options.BotToken))
        {
            var oauthGuilds = await FetchUserOAuthGuildsAsync(user.AccessToken, ct);
            if (oauthGuilds is null)
            {
                return [];
            }

            var botGuildMap = botGuilds.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
            var list = new List<ManageableGuildDto>();
            foreach (var ug in oauthGuilds)
            {
                if (!botGuildMap.TryGetValue(ug.Id, out var botGuildName))
                {
                    continue;
                }

                if (ug.Owner || (ug.Permissions & PermissionAdministrator) == PermissionAdministrator)
                {
                    list.Add(new ManageableGuildDto
                    {
                        Id = ug.Id,
                        Name = string.IsNullOrWhiteSpace(ug.Name) ? botGuildName : ug.Name,
                        RoleLabel = ug.Owner ? "伺服器擁有者" : "Administrator"
                    });
                }
            }

            return list.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // With BotToken configured, check each installed guild live via Discord Bot API so revoked permissions are detected immediately
        var results = new List<ManageableGuildDto>();
        foreach (var (guildId, guildName) in botGuilds)
        {
            var access = await CheckGuildPermissionViaBotTokenAsync(user.UserId, guildId, guildName, ct);
            if (access is { Allowed: true } ok)
            {
                results.Add(new ManageableGuildDto
                {
                    Id = guildId,
                    Name = ok.GuildName,
                    RoleLabel = ok.RoleLabel
                });
            }
        }

        return results.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<GuildAccessCheckResult> CheckGuildManageAccessAsync(
        UserAuthContext user,
        string guildId,
        CancellationToken ct = default)
    {
        if (!user.IsAuthenticated || string.IsNullOrWhiteSpace(user.UserId))
        {
            return new GuildAccessCheckResult(false, guildId, guildId, "尚未登入");
        }

        if (!IsValidSnowflake(guildId))
        {
            return new GuildAccessCheckResult(false, guildId, guildId, "無效的伺服器 ID");
        }

        if (!string.IsNullOrWhiteSpace(_options.BotToken))
        {
            var liveCheck = await CheckGuildPermissionViaBotTokenAsync(user.UserId, guildId, guildId, ct);
            return new GuildAccessCheckResult(
                liveCheck.Allowed,
                guildId,
                liveCheck.GuildName,
                liveCheck.DenialReason);
        }

        // Fallback when BotToken is not configured: verify guild is in synced Bot guilds AND live OAuth /users/@me/guilds
        var syncedGuild = await _stateStore.GetSyncedGuildAsync(guildId, ct);
        if (syncedGuild is null)
        {
            return new GuildAccessCheckResult(false, guildId, guildId, "SuDo_bot 尚未加入此伺服器或無權存取");
        }

        var oauthGuilds = await FetchUserOAuthGuildsAsync(user.AccessToken, ct);
        var match = oauthGuilds?.FirstOrDefault(g => string.Equals(g.Id, guildId, StringComparison.Ordinal));
        if (match is null)
        {
            return new GuildAccessCheckResult(false, guildId, syncedGuild.Name, "您不在此伺服器或無法驗證管理資格");
        }

        var isQualified = match.Owner || (match.Permissions & PermissionAdministrator) == PermissionAdministrator;
        if (!isQualified)
        {
            return new GuildAccessCheckResult(false, guildId, syncedGuild.Name, "您已失去或未具備此伺服器的管理資格");
        }

        return new GuildAccessCheckResult(true, guildId, syncedGuild.Name, null);
    }

    public async Task<IReadOnlyList<GuildChannelInfo>?> TryGetLiveGuildChannelsAsync(
        string guildId,
        CancellationToken ct = default)
    {
        var synced = await _stateStore.GetSyncedGuildAsync(guildId, ct);
        if (synced is not null && synced.Channels.Count > 0)
        {
            return synced.Channels;
        }

        if (string.IsNullOrWhiteSpace(_options.BotToken) || !IsValidSnowflake(guildId))
        {
            return null;
        }

        return await FetchBotSendableChannelsViaApiAsync(guildId, ct);
    }

    public async Task<ChannelValidationResult> ValidateWelcomeChannelAsync(
        string guildId,
        string channelId,
        CancellationToken ct = default)
    {
        if (!IsValidSnowflake(channelId))
        {
            return new ChannelValidationResult(false, "歡迎頻道 ID 格式無效。");
        }

        // First check synced Bot snapshot if available
        var syncedGuild = await _stateStore.GetSyncedGuildAsync(guildId, ct);
        if (syncedGuild is not null && syncedGuild.Channels.Count > 0)
        {
            var ch = syncedGuild.Channels.FirstOrDefault(c => string.Equals(c.Id, channelId, StringComparison.Ordinal));
            if (ch is null)
            {
                return new ChannelValidationResult(false, "指定的頻道不屬於此伺服器或不是可用的文字頻道。");
            }

            if (!ch.CanSendWelcomeMessage)
            {
                return new ChannelValidationResult(false, $"Bot 在頻道 #{ch.Name} 沒有檢視或發送歡迎訊息的權限。");
            }
        }

        // If BotToken is configured, also re-verify live against Discord REST API if synced snapshot was absent
        if ((syncedGuild is null || syncedGuild.Channels.Count == 0) && !string.IsNullOrWhiteSpace(_options.BotToken))
        {
            var liveChannels = await FetchBotSendableChannelsViaApiAsync(guildId, ct);
            if (liveChannels is null)
            {
                return new ChannelValidationResult(false, "無法向 Discord 驗證目標伺服器頻道狀態。");
            }

            var ch = liveChannels.FirstOrDefault(c => string.Equals(c.Id, channelId, StringComparison.Ordinal));
            if (ch is null)
            {
                return new ChannelValidationResult(false, "指定的頻道不存在、不屬於此伺服器或非文字頻道。");
            }

            if (!ch.CanSendWelcomeMessage)
            {
                return new ChannelValidationResult(false, $"Bot 在頻道 #{ch.Name} 缺少發送訊息權限。");
            }
        }

        if (syncedGuild is null && string.IsNullOrWhiteSpace(_options.BotToken))
        {
            return new ChannelValidationResult(false, "目前無法驗證伺服器頻道清單（Bot 尚未同步頻道資訊）。");
        }

        return new ChannelValidationResult(true, null);
    }

    public async Task<ChannelValidationResult> ValidateGuildTextChannelBelongsToGuildAsync(
        string guildId,
        string channelId,
        CancellationToken ct = default)
    {
        if (!IsValidSnowflake(channelId))
        {
            return new ChannelValidationResult(false, "排除清單包含格式無效的頻道 ID。");
        }

        var syncedGuild = await _stateStore.GetSyncedGuildAsync(guildId, ct);
        if (syncedGuild is not null && syncedGuild.Channels.Count > 0)
        {
            var ch = syncedGuild.Channels.FirstOrDefault(c => string.Equals(c.Id, channelId, StringComparison.Ordinal));
            if (ch is null)
            {
                return new ChannelValidationResult(false, $"頻道 ID {channelId} 不屬於此伺服器或不是文字頻道。");
            }

            return new ChannelValidationResult(true, null);
        }

        if (!string.IsNullOrWhiteSpace(_options.BotToken))
        {
            var liveChannels = await FetchBotSendableChannelsViaApiAsync(guildId, ct);
            if (liveChannels is null)
            {
                return new ChannelValidationResult(false, "無法向 Discord 驗證目標伺服器頻道狀態。");
            }

            var ch = liveChannels.FirstOrDefault(c => string.Equals(c.Id, channelId, StringComparison.Ordinal));
            if (ch is null)
            {
                return new ChannelValidationResult(false, $"頻道 ID {channelId} 不存在、不屬於此伺服器或非文字頻道。");
            }

            return new ChannelValidationResult(true, null);
        }

        return new ChannelValidationResult(false, "目前無法驗證伺服器頻道清單（Bot 尚未同步頻道資訊）。");
    }

    public async Task<GuildTicketResourcesSnapshot?> TryGetLiveGuildTicketResourcesAsync(
        string guildId,
        CancellationToken ct = default)
    {
        var synced = await _stateStore.GetSyncedGuildAsync(guildId, ct);
        if (synced is not null &&
            (synced.Channels.Count > 0 || synced.Categories.Count > 0 || synced.Roles.Count > 0 || synced.BotPermissions is not null))
        {
            if ((synced.Categories.Count == 0 || synced.Roles.Count == 0 || synced.BotPermissions is null) &&
                !string.IsNullOrWhiteSpace(_options.BotToken) &&
                IsValidSnowflake(guildId))
            {
                var liveFallback = await FetchBotTicketResourcesViaApiAsync(guildId, ct);
                if (liveFallback is not null)
                {
                    return new GuildTicketResourcesSnapshot(
                        synced.Channels.Count > 0 ? synced.Channels : liveFallback.Channels,
                        synced.Categories.Count > 0 ? synced.Categories : liveFallback.Categories,
                        synced.Roles.Count > 0 ? synced.Roles : liveFallback.Roles,
                        synced.BotPermissions ?? liveFallback.BotPermissions);
                }
            }

            return new GuildTicketResourcesSnapshot(
                synced.Channels,
                synced.Categories,
                synced.Roles,
                synced.BotPermissions);
        }

        if (string.IsNullOrWhiteSpace(_options.BotToken) || !IsValidSnowflake(guildId))
        {
            return null;
        }

        return await FetchBotTicketResourcesViaApiAsync(guildId, ct);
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
            return new ChannelValidationResult(false, "不支援的面板語系，請選擇繁體中文（zh-TW）、English（en-US）或日本語（ja）。");
        }

        var trimmedTitle = request.PanelTitle?.Trim() ?? string.Empty;
        if (trimmedTitle.Length > 120)
        {
            return new ChannelValidationResult(false, "面板標題不可超過 120 字元。");
        }

        var trimmedDesc = request.PanelDescription?.Trim() ?? string.Empty;
        if (trimmedDesc.Length > 2000)
        {
            return new ChannelValidationResult(false, "面板說明不可超過 2000 字元。");
        }

        var rawCategories = request.Categories ?? [];
        if (rawCategories.Count == 0)
        {
            return new ChannelValidationResult(false, "請至少設定一個工單分類（例如：客服諮詢、問題回報）。");
        }

        if (rawCategories.Count > 25)
        {
            return new ChannelValidationResult(false, "工單分類最多可設定 25 個。");
        }

        var seenCatIds = new HashSet<string>(StringComparer.Ordinal);
        var enabledCatCount = 0;
        foreach (var cat in rawCategories)
        {
            if (cat is null)
            {
                return new ChannelValidationResult(false, "工單分類包含無效的空項目。");
            }

            var cid = cat.CategoryId?.Trim() ?? string.Empty;
            var cname = cat.Name?.Trim() ?? string.Empty;
            var cdesc = cat.Description?.Trim() ?? string.Empty;
            if (cid.Length == 0 || cid.Length > 40 || !IsValidCategorySlug(cid))
            {
                return new ChannelValidationResult(false, "工單分類識別碼格式無效（僅限英數字、底線與連字號，最長 40 字元）。");
            }

            if (!seenCatIds.Add(cid))
            {
                return new ChannelValidationResult(false, $"工單分類識別碼「{cid}」重複，請確保每個分類唯一。");
            }

            if (cname.Length == 0 || cname.Length > 80)
            {
                return new ChannelValidationResult(false, "每個工單分類都必須填寫名稱，且不可超過 80 字元。");
            }

            if (cdesc.Length > 100)
            {
                return new ChannelValidationResult(false, $"工單分類「{cname}」的說明不可超過 100 字元。");
            }

            if (cat.Enabled)
            {
                enabledCatCount++;
            }
        }

        if (requireReadyForPublish && enabledCatCount == 0)
        {
            return new ChannelValidationResult(false, "發布或更新開單面板前，請至少啟用一個工單分類。");
        }

        var panelChannelId = request.PanelChannelId?.Trim() ?? string.Empty;
        if (!IsValidSnowflake(panelChannelId))
        {
            return new ChannelValidationResult(false, "請選擇有效的面板發布文字頻道。");
        }

        var openCategoryId = request.OpenCategoryId?.Trim() ?? string.Empty;
        if (!IsValidSnowflake(openCategoryId))
        {
            return new ChannelValidationResult(false, "請選擇有效的「工單建立 Discord 頻道分類」。");
        }

        var archiveCategoryId = request.ArchiveCategoryId?.Trim() ?? string.Empty;
        if (!IsValidSnowflake(archiveCategoryId))
        {
            return new ChannelValidationResult(false, "請選擇有效的「結案封存 Discord 頻道分類」。");
        }

        var roleIds = ChannelListNormalizer.Normalize(request.SupportRoleIds);
        if (roleIds.Count == 0)
        {
            return new ChannelValidationResult(false, "請至少勾選一個客服身分組，以便客服在 Discord 接單與結案。");
        }

        if (roleIds.Count > 50)
        {
            return new ChannelValidationResult(false, "客服身分組最多可選擇 50 個。");
        }

        foreach (var rid in roleIds)
        {
            if (!IsValidSnowflake(rid))
            {
                return new ChannelValidationResult(false, $"客服身分組包含無效的 ID：{rid}。");
            }

            if (string.Equals(rid, guildId, StringComparison.Ordinal))
            {
                return new ChannelValidationResult(false, "不可將 @everyone 設為客服身分組，否則所有成員都會取得私人工單存取權限。");
            }
        }

        var resources = await TryGetLiveGuildTicketResourcesAsync(guildId, ct);
        if (resources is null)
        {
            return new ChannelValidationResult(false, "目前無法驗證伺服器頻道與身分組資訊（Bot 尚未完成同步）。請確認 SuDo 已加入伺服器並連線後再試。");
        }

        if (resources.BotPermissions is { } bp)
        {
            if (!bp.CanManageChannels)
            {
                return new ChannelValidationResult(
                    false,
                    "Bot 缺少「管理頻道（Manage Channels）」權限。請至 Discord「伺服器設定 → 身分組」為 SuDo 開啟「管理頻道」權限後再試。");
            }

            if (!bp.CanManageRoles)
            {
                return new ChannelValidationResult(
                    false,
                    "Bot 缺少「管理身分組／權限（Manage Roles）」權限，無法建立私人工單頻道權限覆寫。請至 Discord「伺服器設定 → 身分組」為 SuDo 開啟此權限後再試。");
            }
        }

        var panelCh = resources.Channels.FirstOrDefault(c => string.Equals(c.Id, panelChannelId, StringComparison.Ordinal));
        if (panelCh is null)
        {
            return new ChannelValidationResult(
                false,
                $"面板發布頻道（{panelChannelId}）不存在、不屬於此伺服器或不是文字頻道。請重新選擇此伺服器的文字頻道。");
        }

        if (!panelCh.CanSendWelcomeMessage)
        {
            return new ChannelValidationResult(
                false,
                $"Bot 在面板頻道 #{panelCh.Name} 缺少檢視或發送訊息權限。請調整 #{panelCh.Name} 的頻道權限覆寫後再試。");
        }

        var openCat = resources.Categories.FirstOrDefault(c => string.Equals(c.Id, openCategoryId, StringComparison.Ordinal));
        if (openCat is null)
        {
            return new ChannelValidationResult(
                false,
                $"工單建立分類（{openCategoryId}）不存在、不屬於此伺服器或不是 Discord 頻道分類。請選擇 Discord 頻道分類（不可填入文字頻道）。");
        }

        if (!openCat.CanManageCategory)
        {
            return new ChannelValidationResult(
                false,
                $"Bot 在工單建立分類「{openCat.Name}」缺少檢視或管理頻道權限。請為 SuDo 開啟該分類的管理頻道權限。");
        }

        var archiveCat = resources.Categories.FirstOrDefault(c => string.Equals(c.Id, archiveCategoryId, StringComparison.Ordinal));
        if (archiveCat is null)
        {
            return new ChannelValidationResult(
                false,
                $"結案封存分類（{archiveCategoryId}）不存在、不屬於此伺服器或不是 Discord 頻道分類。請選擇 Discord 頻道分類（不可填入文字頻道）。");
        }

        if (!archiveCat.CanManageCategory)
        {
            return new ChannelValidationResult(
                false,
                $"Bot 在結案封存分類「{archiveCat.Name}」缺少檢視或管理頻道權限。請為 SuDo 開啟該分類的管理頻道權限。");
        }

        var roleSet = new HashSet<string>(resources.Roles.Select(r => r.Id), StringComparer.Ordinal);
        foreach (var rid in roleIds)
        {
            if (!roleSet.Contains(rid))
            {
                return new ChannelValidationResult(
                    false,
                    $"客服身分組（{rid}）不存在、不屬於此伺服器或為系統代管角色。請重新選擇此伺服器的有效身分組。");
            }
        }

        return new ChannelValidationResult(true, null);
    }

    private static bool IsValidCategorySlug(string id)
    {
        foreach (var ch in id)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidSnowflake(string? id)
    {
        return !string.IsNullOrWhiteSpace(id) && ulong.TryParse(id.Trim(), out var v) && v > 0;
    }

    private async Task<List<(string Id, string Name)>> GetInstalledBotGuildsAsync(CancellationToken ct)
    {
        var synced = await _stateStore.GetSyncedGuildsAsync(ct);
        if (synced.Count > 0)
        {
            return synced.Select(g => (g.Id, g.Name)).ToList();
        }

        if (string.IsNullOrWhiteSpace(_options.BotToken))
        {
            return [];
        }

        using var req = CreateBotRequest(HttpMethod.Get, "/users/@me/guilds");
        using var resp = await SendDiscordAsync(req, ct);
        if (resp is null || !resp.IsSuccessStatusCode)
        {
            return [];
        }

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<(string Id, string Name)>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var id = el.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var name = el.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
            if (!string.IsNullOrWhiteSpace(id))
            {
                list.Add((id!, name ?? id!));
            }
        }

        return list;
    }

    private sealed record BotGuildPermCheck(bool Allowed, string GuildName, string RoleLabel, string? DenialReason);

    private async Task<BotGuildPermCheck> CheckGuildPermissionViaBotTokenAsync(
        string userId,
        string guildId,
        string fallbackName,
        CancellationToken ct)
    {
        using var guildReq = CreateBotRequest(HttpMethod.Get, $"/guilds/{guildId}");
        using var guildResp = await SendDiscordAsync(guildReq, ct);
        if (guildResp is null)
        {
            return new BotGuildPermCheck(false, fallbackName, string.Empty, "無法連線至 Discord 驗證伺服器權限");
        }

        if (guildResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return new BotGuildPermCheck(false, fallbackName, string.Empty, "SuDo_bot 未加入此伺服器或無存取權限");
        }

        if (!guildResp.IsSuccessStatusCode)
        {
            return new BotGuildPermCheck(false, fallbackName, string.Empty, "Discord 伺服器權限查詢失敗");
        }

        using var guildDoc = await JsonDocument.ParseAsync(await guildResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = guildDoc.RootElement;
        var guildName = root.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? fallbackName) : fallbackName;
        var ownerId = root.TryGetProperty("owner_id", out var oProp) ? oProp.GetString() : null;

        if (string.Equals(ownerId, userId, StringComparison.Ordinal))
        {
            return new BotGuildPermCheck(true, guildName, "伺服器擁有者", null);
        }

        var rolePermissions = ParseGuildRolePermissions(root);

        using var memberReq = CreateBotRequest(HttpMethod.Get, $"/guilds/{guildId}/members/{userId}");
        using var memberResp = await SendDiscordAsync(memberReq, ct);
        if (memberResp is null || !memberResp.IsSuccessStatusCode)
        {
            return new BotGuildPermCheck(false, guildName, string.Empty, "您不在此伺服器或無法驗證成員身分");
        }

        using var memberDoc = await JsonDocument.ParseAsync(await memberResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var effectivePerms = ComputeBaseGuildPermissions(guildId, memberDoc.RootElement, rolePermissions);
        if ((effectivePerms & PermissionAdministrator) == PermissionAdministrator)
        {
            return new BotGuildPermCheck(true, guildName, "Administrator", null);
        }

        return new BotGuildPermCheck(false, guildName, string.Empty, "您目前不具備此伺服器的擁有者或 Administrator 權限");
    }

    private async Task<List<GuildChannelInfo>?> FetchBotSendableChannelsViaApiAsync(string guildId, CancellationToken ct)
    {
        using var meReq = CreateBotRequest(HttpMethod.Get, "/users/@me");
        using var meResp = await SendDiscordAsync(meReq, ct);
        if (meResp is null || !meResp.IsSuccessStatusCode)
        {
            return null;
        }

        using var meDoc = await JsonDocument.ParseAsync(await meResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var botUserId = meDoc.RootElement.TryGetProperty("id", out var botIdProp) ? botIdProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(botUserId))
        {
            return null;
        }

        using var guildReq = CreateBotRequest(HttpMethod.Get, $"/guilds/{guildId}");
        using var guildResp = await SendDiscordAsync(guildReq, ct);
        if (guildResp is null || !guildResp.IsSuccessStatusCode)
        {
            return null;
        }

        using var guildDoc = await JsonDocument.ParseAsync(await guildResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var guildRoot = guildDoc.RootElement;
        var ownerId = guildRoot.TryGetProperty("owner_id", out var oProp) ? oProp.GetString() : null;
        var rolePerms = ParseGuildRolePermissions(guildRoot);

        using var botMemberReq = CreateBotRequest(HttpMethod.Get, $"/guilds/{guildId}/members/{botUserId}");
        using var botMemberResp = await SendDiscordAsync(botMemberReq, ct);
        if (botMemberResp is null || !botMemberResp.IsSuccessStatusCode)
        {
            return null;
        }

        using var botMemberDoc = await JsonDocument.ParseAsync(await botMemberResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var botRoles = ParseMemberRoleIds(botMemberDoc.RootElement);
        var basePerms = string.Equals(ownerId, botUserId, StringComparison.Ordinal)
            ? ulong.MaxValue
            : ComputeBaseGuildPermissions(guildId, botMemberDoc.RootElement, rolePerms);

        using var chReq = CreateBotRequest(HttpMethod.Get, $"/guilds/{guildId}/channels");
        using var chResp = await SendDiscordAsync(chReq, ct);
        if (chResp is null || !chResp.IsSuccessStatusCode)
        {
            return null;
        }

        using var chDoc = await JsonDocument.ParseAsync(await chResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (chDoc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<GuildChannelInfo>();
        foreach (var chEl in chDoc.RootElement.EnumerateArray())
        {
            var type = chEl.TryGetProperty("type", out var tProp) && tProp.TryGetInt32(out var tv) ? tv : -1;
            if (type != ChannelTypeGuildText)
            {
                continue;
            }

            var chId = chEl.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var chName = chEl.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(chId))
            {
                continue;
            }

            var chanPerms = ComputeChannelPermissions(basePerms, guildId, botUserId!, botRoles, chEl);
            var canSend = (chanPerms & (PermissionViewChannel | PermissionSendMessages)) ==
                          (PermissionViewChannel | PermissionSendMessages);

            list.Add(new GuildChannelInfo
            {
                Id = chId!,
                Name = chName ?? chId!,
                CanSendWelcomeMessage = canSend
            });
        }

        return list;
    }

    private async Task<GuildTicketResourcesSnapshot?> FetchBotTicketResourcesViaApiAsync(string guildId, CancellationToken ct)
    {
        using var meReq = CreateBotRequest(HttpMethod.Get, "/users/@me");
        using var meResp = await SendDiscordAsync(meReq, ct);
        if (meResp is null || !meResp.IsSuccessStatusCode)
        {
            return null;
        }

        using var meDoc = await JsonDocument.ParseAsync(await meResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var botUserId = meDoc.RootElement.TryGetProperty("id", out var botIdProp) ? botIdProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(botUserId))
        {
            return null;
        }

        using var guildReq = CreateBotRequest(HttpMethod.Get, $"/guilds/{guildId}");
        using var guildResp = await SendDiscordAsync(guildReq, ct);
        if (guildResp is null || !guildResp.IsSuccessStatusCode)
        {
            return null;
        }

        using var guildDoc = await JsonDocument.ParseAsync(await guildResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var guildRoot = guildDoc.RootElement;
        var ownerId = guildRoot.TryGetProperty("owner_id", out var oProp) ? oProp.GetString() : null;
        var rolePerms = ParseGuildRolePermissions(guildRoot);
        var selectableRoles = ParseSelectableGuildRoles(guildId, guildRoot);

        using var botMemberReq = CreateBotRequest(HttpMethod.Get, $"/guilds/{guildId}/members/{botUserId}");
        using var botMemberResp = await SendDiscordAsync(botMemberReq, ct);
        if (botMemberResp is null || !botMemberResp.IsSuccessStatusCode)
        {
            return null;
        }

        using var botMemberDoc = await JsonDocument.ParseAsync(await botMemberResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var botRoles = ParseMemberRoleIds(botMemberDoc.RootElement);
        var basePerms = string.Equals(ownerId, botUserId, StringComparison.Ordinal)
            ? ulong.MaxValue
            : ComputeBaseGuildPermissions(guildId, botMemberDoc.RootElement, rolePerms);

        using var chReq = CreateBotRequest(HttpMethod.Get, $"/guilds/{guildId}/channels");
        using var chResp = await SendDiscordAsync(chReq, ct);
        if (chResp is null || !chResp.IsSuccessStatusCode)
        {
            return null;
        }

        using var chDoc = await JsonDocument.ParseAsync(await chResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (chDoc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var textChannels = new List<GuildChannelInfo>();
        var categories = new List<GuildCategoryInfo>();
        foreach (var chEl in chDoc.RootElement.EnumerateArray())
        {
            var type = chEl.TryGetProperty("type", out var tProp) && tProp.TryGetInt32(out var tv) ? tv : -1;
            var chId = chEl.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var chName = chEl.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(chId))
            {
                continue;
            }

            var chanPerms = ComputeChannelPermissions(basePerms, guildId, botUserId!, botRoles, chEl);
            if (type == ChannelTypeGuildText)
            {
                var canSend = (chanPerms & (PermissionViewChannel | PermissionSendMessages | PermissionEmbedLinks | PermissionReadHistory)) ==
                              (PermissionViewChannel | PermissionSendMessages | PermissionEmbedLinks | PermissionReadHistory);
                textChannels.Add(new GuildChannelInfo
                {
                    Id = chId!,
                    Name = chName ?? chId!,
                    CanSendWelcomeMessage = canSend
                });
            }
            else if (type == ChannelTypeGuildCategory)
            {
                var canManageCat = (chanPerms & (PermissionViewChannel | PermissionManageChannels)) ==
                                   (PermissionViewChannel | PermissionManageChannels);
                categories.Add(new GuildCategoryInfo
                {
                    Id = chId!,
                    Name = chName ?? chId!,
                    CanManageCategory = canManageCat
                });
            }
        }

        var botPermsInfo = new GuildBotPermissionsInfo
        {
            CanManageChannels = (basePerms & PermissionManageChannels) == PermissionManageChannels,
            CanManageRoles = (basePerms & PermissionManageRoles) == PermissionManageRoles,
            CanViewChannels = (basePerms & PermissionViewChannel) == PermissionViewChannel,
            CanSendMessages = (basePerms & PermissionSendMessages) == PermissionSendMessages,
            CanEmbedLinks = (basePerms & PermissionEmbedLinks) == PermissionEmbedLinks
        };

        return new GuildTicketResourcesSnapshot(textChannels, categories, selectableRoles, botPermsInfo);
    }

    private static List<GuildRoleInfo> ParseSelectableGuildRoles(string guildId, JsonElement guildRoot)
    {
        var list = new List<GuildRoleInfo>();
        if (!guildRoot.TryGetProperty("roles", out var rolesEl) || rolesEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var r in rolesEl.EnumerateArray())
        {
            var id = r.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || string.Equals(id, guildId, StringComparison.Ordinal))
            {
                continue;
            }

            if (r.TryGetProperty("tags", out var tagsEl) &&
                tagsEl.ValueKind == JsonValueKind.Object &&
                tagsEl.TryGetProperty("bot_id", out _))
            {
                continue;
            }

            var name = r.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
            list.Add(new GuildRoleInfo
            {
                Id = id!,
                Name = string.IsNullOrWhiteSpace(name) ? id! : name!
            });
        }

        return list;
    }

    private static Dictionary<string, ulong> ParseGuildRolePermissions(JsonElement guildRoot)
    {
        var map = new Dictionary<string, ulong>(StringComparer.Ordinal);
        if (!guildRoot.TryGetProperty("roles", out var rolesEl) || rolesEl.ValueKind != JsonValueKind.Array)
        {
            return map;
        }

        foreach (var r in rolesEl.EnumerateArray())
        {
            var id = r.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var permStr = r.TryGetProperty("permissions", out var pProp) ? pProp.GetString() : null;
            if (!string.IsNullOrWhiteSpace(id) && ulong.TryParse(permStr, out var pv))
            {
                map[id!] = pv;
            }
        }

        return map;
    }

    private static HashSet<string> ParseMemberRoleIds(JsonElement memberRoot)
    {
        var roles = new HashSet<string>(StringComparer.Ordinal);
        if (memberRoot.TryGetProperty("roles", out var rolesEl) && rolesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in rolesEl.EnumerateArray())
            {
                var id = r.GetString();
                if (!string.IsNullOrWhiteSpace(id))
                {
                    roles.Add(id!);
                }
            }
        }

        return roles;
    }

    private static ulong ComputeBaseGuildPermissions(
        string guildId,
        JsonElement memberRoot,
        Dictionary<string, ulong> rolePermissions)
    {
        ulong perms = 0;
        if (rolePermissions.TryGetValue(guildId, out var everyonePerms))
        {
            perms |= everyonePerms;
        }

        foreach (var roleId in ParseMemberRoleIds(memberRoot))
        {
            if (rolePermissions.TryGetValue(roleId, out var rp))
            {
                perms |= rp;
            }
        }

        if ((perms & PermissionAdministrator) == PermissionAdministrator)
        {
            return ulong.MaxValue;
        }

        return perms;
    }

    private static ulong ComputeChannelPermissions(
        ulong basePerms,
        string guildId,
        string memberId,
        HashSet<string> memberRoles,
        JsonElement channelElement)
    {
        if ((basePerms & PermissionAdministrator) == PermissionAdministrator)
        {
            return ulong.MaxValue;
        }

        var perms = basePerms;
        if (!channelElement.TryGetProperty("permission_overwrites", out var owArr) ||
            owArr.ValueKind != JsonValueKind.Array)
        {
            return perms;
        }

        ulong everyoneAllow = 0, everyoneDeny = 0;
        ulong roleAllow = 0, roleDeny = 0;
        ulong memberAllow = 0, memberDeny = 0;
        var hasMemberOverwrite = false;

        foreach (var ow in owArr.EnumerateArray())
        {
            var id = ow.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var type = ow.TryGetProperty("type", out var tProp) && tProp.TryGetInt32(out var tv) ? tv : -1;
            var allow = ow.TryGetProperty("allow", out var aProp) && ulong.TryParse(aProp.GetString(), out var av) ? av : 0UL;
            var deny = ow.TryGetProperty("deny", out var dProp) && ulong.TryParse(dProp.GetString(), out var dv) ? dv : 0UL;

            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            if (type == 0 && string.Equals(id, guildId, StringComparison.Ordinal))
            {
                everyoneAllow = allow;
                everyoneDeny = deny;
            }
            else if (type == 0 && memberRoles.Contains(id!))
            {
                roleAllow |= allow;
                roleDeny |= deny;
            }
            else if (type == 1 && string.Equals(id, memberId, StringComparison.Ordinal))
            {
                hasMemberOverwrite = true;
                memberAllow = allow;
                memberDeny = deny;
            }
        }

        perms &= ~everyoneDeny;
        perms |= everyoneAllow;

        perms &= ~roleDeny;
        perms |= roleAllow;

        if (hasMemberOverwrite)
        {
            perms &= ~memberDeny;
            perms |= memberAllow;
        }

        return perms;
    }

    private sealed record OAuthGuildEntry(string Id, string Name, bool Owner, ulong Permissions);

    private async Task<List<OAuthGuildEntry>?> FetchUserOAuthGuildsAsync(string? accessToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        var baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/users/@me/guilds");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var resp = await SendDiscordAsync(req, ct);
        if (resp is null || !resp.IsSuccessStatusCode)
        {
            return null;
        }

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<OAuthGuildEntry>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var id = el.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var name = el.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
            var owner = el.TryGetProperty("owner", out var oProp) && oProp.ValueKind == JsonValueKind.True;
            ulong perms = 0;
            if (el.TryGetProperty("permissions", out var pProp))
            {
                if (pProp.ValueKind == JsonValueKind.String)
                {
                    ulong.TryParse(pProp.GetString(), out perms);
                }
                else if (pProp.ValueKind == JsonValueKind.Number)
                {
                    pProp.TryGetUInt64(out perms);
                }
            }

            if (!string.IsNullOrWhiteSpace(id))
            {
                list.Add(new OAuthGuildEntry(id!, name ?? id!, owner, perms));
            }
        }

        return list;
    }

    private HttpRequestMessage CreateBotRequest(HttpMethod method, string relativePath)
    {
        var baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        var req = new HttpRequestMessage(method, $"{baseUrl}{relativePath}");
        req.Headers.TryAddWithoutValidation("Authorization", $"Bot {_options.BotToken.Trim()}");
        return req;
    }

    private async Task<HttpResponseMessage?> SendDiscordAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("DiscordApi");
            return await client.SendAsync(request, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Discord API request failed for {Method} {Uri}", request.Method, request.RequestUri);
            return null;
        }
    }
}
