using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public sealed class SupabaseUpstreamException : Exception
{
    public int UpstreamStatusCode { get; }
    public string HttpMethodName { get; }
    public string EndpointPath { get; }
    public string? UpstreamErrorCode { get; }
    public string RedactedSummary { get; }

    public SupabaseUpstreamException(
        int upstreamStatusCode,
        string httpMethodName,
        string endpointPath,
        string? upstreamErrorCode,
        string redactedSummary,
        Exception? innerException = null)
        : base(redactedSummary, innerException)
    {
        UpstreamStatusCode = upstreamStatusCode;
        HttpMethodName = httpMethodName;
        EndpointPath = endpointPath;
        UpstreamErrorCode = upstreamErrorCode;
        RedactedSummary = redactedSummary;
    }
}

public static class DiagnosticRedactor
{
    private static readonly Regex OpaqueSupabaseKeyPattern = new(
        @"sb_(?:secret|publishable)_[A-Za-z0-9_\-]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JwtPattern = new(
        @"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+",
        RegexOptions.Compiled);

    private static readonly Regex AuthHeaderValuePattern = new(
        @"(?i)\b(Bearer|Bot)\s+[A-Za-z0-9_\-\.]+",
        RegexOptions.Compiled);

    public static string Sanitize(string? text, params string?[] knownSecrets)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sanitized = text;
        foreach (var secret in knownSecrets)
        {
            var trimmed = secret?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && trimmed.Length >= 4)
            {
                sanitized = sanitized.Replace(trimmed, "[REDACTED]", StringComparison.Ordinal);
            }
        }

        sanitized = OpaqueSupabaseKeyPattern.Replace(sanitized, "sb_[REDACTED]");
        sanitized = JwtPattern.Replace(sanitized, "[REDACTED_JWT]");
        sanitized = AuthHeaderValuePattern.Replace(sanitized, "$1 [REDACTED]");
        return sanitized.Length > 320 ? $"{sanitized[..320]}..." : sanitized;
    }
}

public interface IWelcomePersistenceBackend
{
    string BackendKind { get; }

    Task<PortalRuntimeMetadata> ReadRuntimeMetadataAsync(CancellationToken ct = default);

    Task WriteRuntimeMetadataAsync(PortalRuntimeMetadata metadata, CancellationToken ct = default);

    Task<Dictionary<string, GuildWelcomeState>> GetAllGuildStatesAsync(CancellationToken ct = default);

    Task<GuildWelcomeState?> GetGuildStateAsync(string guildId, CancellationToken ct = default);

    Task<GuildWelcomeState> SeedGuildIfAbsentAsync(
        string guildId,
        InitialWelcomeSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<GuildWelcomeState?> AdoptNewerBotSlashVersionAsync(
        string guildId,
        InitialWelcomeSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<GuildWelcomeState?> AdoptNewerBotLeaveVersionAsync(
        string guildId,
        InitialWelcomeSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<GuildWelcomeState> SavePendingWelcomeAtomicAsync(
        string guildId,
        bool enabled,
        string channelId,
        string welcomeMessage,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<bool> AckWelcomeVersionAtomicAsync(
        string guildId,
        long version,
        bool success,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<GuildWelcomeState> SavePendingLeaveAtomicAsync(
        string guildId,
        bool enabled,
        string channelId,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<bool> AckLeaveVersionAtomicAsync(
        string guildId,
        long version,
        bool success,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<Dictionary<string, GuildMessageLogState>> GetAllMessageLogStatesAsync(CancellationToken ct = default);

    Task<GuildMessageLogState?> GetMessageLogStateAsync(string guildId, CancellationToken ct = default);

    Task<GuildMessageLogState> SeedMessageLogIfAbsentAsync(
        string guildId,
        InitialMessageLogSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<GuildMessageLogState?> AdoptNewerBotMessageLogVersionAsync(
        string guildId,
        InitialMessageLogSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<GuildMessageLogState> SavePendingMessageLogAtomicAsync(
        string guildId,
        string editChannelId,
        string deleteChannelId,
        IReadOnlyList<string> ignoredChannelIds,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<bool> AckMessageLogVersionAtomicAsync(
        string guildId,
        long version,
        bool success,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task AppendFailureAsync(ApplyFailureEntry entry, int maxRecords, CancellationToken ct = default);

    Task<IReadOnlyList<ApplyFailureEntry>> GetRecentFailuresAsync(int limit, CancellationToken ct = default);

    Task<Dictionary<string, GuildTicketSettingsState>> GetAllTicketSettingsStatesAsync(CancellationToken ct = default);

    Task<GuildTicketSettingsState?> GetTicketSettingsStateAsync(string guildId, CancellationToken ct = default);

    Task<GuildTicketSettingsState> SaveTicketSettingsAtomicAsync(
        string guildId,
        SaveTicketSettingsRequest request,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<GuildTicketSettingsState> RequestTicketPanelPublishAtomicAsync(
        string guildId,
        string requestedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<bool> AckTicketPanelPublishAtomicAsync(
        string guildId,
        long publishVersion,
        bool success,
        string? channelId,
        string? messageId,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    Task<IReadOnlyList<GuildTicketRecord>> GetGuildTicketsAsync(
        string guildId,
        CancellationToken ct = default);

    Task<GuildTicketRecord?> GetTicketByIdAsync(
        long ticketId,
        CancellationToken ct = default);

    Task<int> SyncTicketChannelPresenceAtomicAsync(
        string guildId,
        IReadOnlyList<string> liveChannelIds,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);
}

public sealed class PortalRuntimeMetadata
{
    public DateTimeOffset? LastHeartbeatUtc { get; set; }
    public bool? BotIsConnected { get; set; }
    public string? BotTag { get; set; }
    public Dictionary<string, BotGuildSnapshot> Guilds { get; set; } = new(StringComparer.Ordinal);
}

public static class ChannelListNormalizer
{
    public static List<string> Normalize(IEnumerable<string>? raw)
    {
        var list = new List<string>();
        if (raw is null)
        {
            return list;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            var trimmed = item?.Trim() ?? string.Empty;
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                list.Add(trimmed);
            }
        }

        return list;
    }
}

public static class TicketCategoryListNormalizer
{
    public static string NormalizePanelLocale(string? raw)
    {
        var trimmed = raw?.Trim() ?? string.Empty;
        return trimmed is "zh-TW" or "en-US" or "ja" ? trimmed : "zh-TW";
    }

    public static List<TicketCategoryDto> Normalize(IEnumerable<TicketCategoryDto>? raw)
    {
        var list = new List<TicketCategoryDto>();
        if (raw is null)
        {
            return list;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var order = 0;
        foreach (var item in raw)
        {
            if (item is null)
            {
                continue;
            }

            var id = item.CategoryId?.Trim() ?? string.Empty;
            var name = item.Name?.Trim() ?? string.Empty;
            if (id.Length == 0 || name.Length == 0 || !seen.Add(id))
            {
                continue;
            }

            var desc = item.Description?.Trim() ?? string.Empty;
            order++;
            list.Add(new TicketCategoryDto
            {
                CategoryId = id.Length > 64 ? id[..64] : id,
                Name = name.Length > 80 ? name[..80] : name,
                Description = desc.Length > 100 ? desc[..100] : desc,
                Enabled = item.Enabled,
                SortOrder = order
            });
        }

        return list;
    }
}

/// <summary>
/// Supabase PostgreSQL persistence via PostgREST (/rest/v1/ and /rest/v1/rpc/*) using server-side
/// SUPABASE_SERVICE_ROLE_KEY. All version allocations, ACKs, and seeds run atomically inside PostgreSQL
/// with row-level locking so stale application snapshots can never overwrite newer versions or other columns.
/// </summary>
public sealed class SupabaseWelcomePersistenceBackend : IWelcomePersistenceBackend
{
    private static readonly JsonSerializerOptions SnakeCaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SupabaseOptions _options;
    private PortalRuntimeMetadata _runtimeMetadata = new();

    public SupabaseWelcomePersistenceBackend(
        IHttpClientFactory httpClientFactory,
        IOptions<SupabaseOptions> options)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
    }

    public string BackendKind => "Supabase";

    public Task<PortalRuntimeMetadata> ReadRuntimeMetadataAsync(CancellationToken ct = default)
    {
        return Task.FromResult(_runtimeMetadata);
    }

    public Task WriteRuntimeMetadataAsync(PortalRuntimeMetadata metadata, CancellationToken ct = default)
    {
        _runtimeMetadata = metadata;
        return Task.CompletedTask;
    }

    public async Task<Dictionary<string, GuildWelcomeState>> GetAllGuildStatesAsync(CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, "/rest/v1/welcome_guild_settings?select=*");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseWelcomeRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct) ?? [];

        var map = new Dictionary<string, GuildWelcomeState>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.GuildId))
            {
                continue;
            }
            map[row.GuildId] = MapRowToDomain(row);
        }

        return map;
    }

    public async Task<GuildWelcomeState?> GetGuildStateAsync(string guildId, CancellationToken ct = default)
    {
        var encodedId = Uri.EscapeDataString(guildId);
        using var req = CreateRequest(HttpMethod.Get, $"/rest/v1/welcome_guild_settings?guild_id=eq.{encodedId}&select=*&limit=1");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseWelcomeRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct);

        var first = rows?.FirstOrDefault();
        return first is null ? null : MapRowToDomain(first);
    }

    public async Task<GuildWelcomeState> SeedGuildIfAbsentAsync(
        string guildId,
        InitialWelcomeSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var args = new
        {
            p_guild_id = guildId,
            p_enabled = seed.Enabled,
            p_channel_id = seed.ChannelId ?? string.Empty,
            p_remove_channel_id = seed.RemoveChannelId ?? string.Empty,
            p_welcome_message = string.IsNullOrWhiteSpace(seed.WelcomeMessage) ? "Welcome {user}!" : seed.WelcomeMessage,
            p_version = Math.Max(1L, seed.AppliedVersion ?? 1L),
            p_updated_by = "bot-seed"
        };

        var row = await InvokeSingleRowRpcAsync<SupabaseWelcomeRow>("seed_guild_welcome_if_absent", args, ct);
        return MapRowToDomain(row);
    }

    public async Task<GuildWelcomeState?> AdoptNewerBotSlashVersionAsync(
        string guildId,
        InitialWelcomeSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        if (!seed.AppliedVersion.HasValue || seed.AppliedVersion.Value <= 0)
        {
            return null;
        }

        var args = new
        {
            p_guild_id = guildId,
            p_channel_id = seed.Enabled ? (seed.ChannelId ?? string.Empty) : string.Empty,
            p_expected_base_version = Math.Max(0L, seed.AppliedVersion.Value - 1)
        };

        var row = await InvokeSingleRowRpcAsync<SupabaseWelcomeRow>("apply_slash_join_channel", args, ct);
        return MapRowToDomain(row);
    }

    public Task<GuildWelcomeState?> AdoptNewerBotLeaveVersionAsync(
        string guildId,
        InitialWelcomeSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        // When Supabase is configured, Python WelcomeStore already committed `/set_remove_ch` directly to Supabase.
        return GetGuildStateAsync(guildId, ct);
    }

    public async Task<GuildWelcomeState> SavePendingWelcomeAtomicAsync(
        string guildId,
        bool enabled,
        string channelId,
        string welcomeMessage,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var args = new
        {
            p_guild_id = guildId,
            p_enabled = enabled,
            p_channel_id = enabled ? channelId.Trim() : string.Empty,
            p_welcome_message = welcomeMessage?.Trim() ?? string.Empty,
            p_updated_by = updatedByUserId
        };

        var row = await InvokeSingleRowRpcAsync<SupabaseWelcomeRow>("save_pending_welcome_setting", args, ct);
        return MapRowToDomain(row);
    }

    public async Task<bool> AckWelcomeVersionAtomicAsync(
        string guildId,
        long version,
        bool success,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        return await InvokeBoolRpcAsync(
            "ack_welcome_setting_version",
            new
            {
                p_guild_id = guildId,
                p_version = version,
                p_success = success,
                p_reason = failureReason
            },
            ct);
    }

    public async Task<GuildWelcomeState> SavePendingLeaveAtomicAsync(
        string guildId,
        bool enabled,
        string channelId,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var args = new
        {
            p_guild_id = guildId,
            p_enabled = enabled,
            p_channel_id = enabled ? channelId.Trim() : string.Empty,
            p_updated_by = updatedByUserId
        };

        var row = await InvokeSingleRowRpcAsync<SupabaseWelcomeRow>("save_pending_leave_setting", args, ct);
        return MapRowToDomain(row);
    }

    public async Task<bool> AckLeaveVersionAtomicAsync(
        string guildId,
        long version,
        bool success,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        return await InvokeBoolRpcAsync(
            "ack_leave_setting_version",
            new
            {
                p_guild_id = guildId,
                p_version = version,
                p_success = success,
                p_reason = failureReason
            },
            ct);
    }

    public async Task<Dictionary<string, GuildMessageLogState>> GetAllMessageLogStatesAsync(CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, "/rest/v1/guild_message_log_settings?select=*");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseMessageLogRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct) ?? [];

        var map = new Dictionary<string, GuildMessageLogState>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.GuildId))
            {
                continue;
            }
            map[row.GuildId] = MapMessageLogRowToDomain(row);
        }

        return map;
    }

    public async Task<GuildMessageLogState?> GetMessageLogStateAsync(string guildId, CancellationToken ct = default)
    {
        var encodedId = Uri.EscapeDataString(guildId);
        using var req = CreateRequest(HttpMethod.Get, $"/rest/v1/guild_message_log_settings?guild_id=eq.{encodedId}&select=*&limit=1");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseMessageLogRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct);

        var first = rows?.FirstOrDefault();
        return first is null ? null : MapMessageLogRowToDomain(first);
    }

    public async Task<GuildMessageLogState> SeedMessageLogIfAbsentAsync(
        string guildId,
        InitialMessageLogSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var args = new
        {
            p_guild_id = guildId,
            p_edit_channel_id = seed.EditChannelId?.Trim() ?? string.Empty,
            p_delete_channel_id = seed.DeleteChannelId?.Trim() ?? string.Empty,
            p_ignored_channel_ids = ChannelListNormalizer.Normalize(seed.IgnoredChannelIds),
            p_version = Math.Max(1L, seed.AppliedVersion ?? 1L),
            p_updated_by = "bot-seed"
        };

        var row = await InvokeSingleRowRpcAsync<SupabaseMessageLogRow>("seed_guild_message_log_if_absent", args, ct);
        return MapMessageLogRowToDomain(row);
    }

    public Task<GuildMessageLogState?> AdoptNewerBotMessageLogVersionAsync(
        string guildId,
        InitialMessageLogSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        // When Supabase is configured, Python MsgManageStore already committed the slash mutation directly to Supabase.
        return GetMessageLogStateAsync(guildId, ct);
    }

    public async Task<GuildMessageLogState> SavePendingMessageLogAtomicAsync(
        string guildId,
        string editChannelId,
        string deleteChannelId,
        IReadOnlyList<string> ignoredChannelIds,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var args = new
        {
            p_guild_id = guildId,
            p_edit_channel_id = editChannelId?.Trim() ?? string.Empty,
            p_delete_channel_id = deleteChannelId?.Trim() ?? string.Empty,
            p_ignored_channel_ids = ChannelListNormalizer.Normalize(ignoredChannelIds),
            p_updated_by = updatedByUserId
        };

        var row = await InvokeSingleRowRpcAsync<SupabaseMessageLogRow>("save_pending_message_log_setting", args, ct);
        return MapMessageLogRowToDomain(row);
    }

    public async Task<bool> AckMessageLogVersionAtomicAsync(
        string guildId,
        long version,
        bool success,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        return await InvokeBoolRpcAsync(
            "ack_message_log_setting_version",
            new
            {
                p_guild_id = guildId,
                p_version = version,
                p_success = success,
                p_reason = failureReason
            },
            ct);
    }

    public async Task AppendFailureAsync(ApplyFailureEntry entry, int maxRecords, CancellationToken ct = default)
    {
        var row = new SupabaseFailureInsertRow
        {
            OccurredAt = entry.TimestampUtc,
            GuildId = entry.GuildId,
            GuildName = entry.GuildName,
            Version = entry.Version,
            Reason = entry.Reason
        };
        var payload = JsonSerializer.Serialize(row, SnakeCaseJsonOptions);

        using var req = CreateRequest(HttpMethod.Post, "/rest/v1/welcome_apply_failures");
        req.Headers.TryAddWithoutValidation("Prefer", "return=minimal");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var _ = await SendRequiredAsync(req, ct);
    }

    public async Task<IReadOnlyList<ApplyFailureEntry>> GetRecentFailuresAsync(int limit, CancellationToken ct = default)
    {
        var effectiveLimit = Math.Clamp(limit, 1, 500);
        using var req = CreateRequest(
            HttpMethod.Get,
            $"/rest/v1/welcome_apply_failures?select=occurred_at,guild_id,guild_name,version,reason&order=occurred_at.desc,id.desc&limit={effectiveLimit}");
        using var resp = await SendRequiredAsync(req, ct);

        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseFailureInsertRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct) ?? [];

        return rows.Select(r => new ApplyFailureEntry
        {
            TimestampUtc = r.OccurredAt,
            GuildId = r.GuildId,
            GuildName = r.GuildName,
            Version = r.Version,
            Reason = r.Reason
        }).ToList();
    }

    public async Task<Dictionary<string, GuildTicketSettingsState>> GetAllTicketSettingsStatesAsync(CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, "/rest/v1/guild_ticket_settings?select=*");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseTicketSettingsRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct) ?? [];

        var map = new Dictionary<string, GuildTicketSettingsState>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.GuildId))
            {
                continue;
            }
            map[row.GuildId] = MapTicketSettingsRowToDomain(row);
        }

        return map;
    }

    public async Task<GuildTicketSettingsState?> GetTicketSettingsStateAsync(string guildId, CancellationToken ct = default)
    {
        var encodedId = Uri.EscapeDataString(guildId);
        using var req = CreateRequest(HttpMethod.Get, $"/rest/v1/guild_ticket_settings?guild_id=eq.{encodedId}&select=*&limit=1");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseTicketSettingsRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct);

        var first = rows?.FirstOrDefault();
        return first is null ? null : MapTicketSettingsRowToDomain(first);
    }

    public async Task<GuildTicketSettingsState> SaveTicketSettingsAtomicAsync(
        string guildId,
        SaveTicketSettingsRequest request,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var normalizedCategories = TicketCategoryListNormalizer.Normalize(request.Categories)
            .Select(c => new SupabaseTicketCategoryItem
            {
                CategoryId = c.CategoryId,
                Name = c.Name,
                Description = c.Description,
                Enabled = c.Enabled,
                SortOrder = c.SortOrder
            })
            .ToList();

        var args = new
        {
            p_guild_id = guildId,
            p_panel_locale = TicketCategoryListNormalizer.NormalizePanelLocale(request.PanelLocale),
            p_panel_title = request.PanelTitle?.Trim() ?? string.Empty,
            p_panel_description = request.PanelDescription?.Trim() ?? string.Empty,
            p_panel_channel_id = request.PanelChannelId?.Trim() ?? string.Empty,
            p_open_category_id = request.OpenCategoryId?.Trim() ?? string.Empty,
            p_archive_category_id = request.ArchiveCategoryId?.Trim() ?? string.Empty,
            p_support_role_ids = ChannelListNormalizer.Normalize(request.SupportRoleIds),
            p_categories = normalizedCategories,
            p_updated_by = updatedByUserId
        };

        var row = await InvokeSingleRowRpcAsync<SupabaseTicketSettingsRow>("save_guild_ticket_settings", args, ct);
        return MapTicketSettingsRowToDomain(row);
    }

    public async Task<GuildTicketSettingsState> RequestTicketPanelPublishAtomicAsync(
        string guildId,
        string requestedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var args = new
        {
            p_guild_id = guildId,
            p_requested_by = requestedByUserId
        };

        var row = await InvokeSingleRowRpcAsync<SupabaseTicketSettingsRow>("request_ticket_panel_publish", args, ct);
        return MapTicketSettingsRowToDomain(row);
    }

    public async Task<bool> AckTicketPanelPublishAtomicAsync(
        string guildId,
        long publishVersion,
        bool success,
        string? channelId,
        string? messageId,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        return await InvokeBoolRpcAsync(
            "ack_ticket_panel_publish",
            new
            {
                p_guild_id = guildId,
                p_publish_version = publishVersion,
                p_success = success,
                p_channel_id = channelId?.Trim() ?? string.Empty,
                p_message_id = messageId?.Trim() ?? string.Empty,
                p_reason = failureReason
            },
            ct);
    }

    public async Task<IReadOnlyList<GuildTicketRecord>> GetGuildTicketsAsync(
        string guildId,
        CancellationToken ct = default)
    {
        var encodedId = Uri.EscapeDataString(guildId);
        using var req = CreateRequest(
            HttpMethod.Get,
            $"/rest/v1/guild_tickets?guild_id=eq.{encodedId}&select=id,guild_id,ticket_number,requester_user_id,requester_display_name,category_id,category_name,status,channel_id,control_message_id,channel_exists,claimed_by_user_id,claimed_by_display_name,claimed_at,closed_by_user_id,closed_by_display_name,closed_at,last_error,created_at,updated_at&order=ticket_number.desc");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseTicketRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct) ?? [];

        return rows.Select(MapTicketRowToDomain).ToList();
    }

    public async Task<GuildTicketRecord?> GetTicketByIdAsync(
        long ticketId,
        CancellationToken ct = default)
    {
        using var req = CreateRequest(
            HttpMethod.Get,
            $"/rest/v1/guild_tickets?id=eq.{ticketId}&select=id,guild_id,ticket_number,requester_user_id,requester_display_name,category_id,category_name,status,channel_id,control_message_id,channel_exists,claimed_by_user_id,claimed_by_display_name,claimed_at,closed_by_user_id,closed_by_display_name,closed_at,last_error,created_at,updated_at&limit=1");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseTicketRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct);

        var first = rows?.FirstOrDefault();
        return first is null ? null : MapTicketRowToDomain(first);
    }

    public async Task<int> SyncTicketChannelPresenceAtomicAsync(
        string guildId,
        IReadOnlyList<string> liveChannelIds,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(
            new
            {
                p_guild_id = guildId,
                p_live_channel_ids = ChannelListNormalizer.Normalize(liveChannelIds)
            },
            SnakeCaseJsonOptions);
        using var req = CreateRequest(HttpMethod.Post, "/rest/v1/rpc/sync_guild_ticket_channel_presence");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await SendRequiredAsync(req, ct);
        return await JsonSerializer.DeserializeAsync<int>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct);
    }

    private async Task<TRow> InvokeSingleRowRpcAsync<TRow>(
        string functionName,
        object args,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(args, SnakeCaseJsonOptions);
        using var req = CreateRequest(HttpMethod.Post, $"/rest/v1/rpc/{functionName}");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<TRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct);

        return rows is { Count: > 0 }
            ? rows[0]
            : throw new InvalidOperationException($"Supabase RPC {functionName} returned no rows.");
    }

    private async Task<bool> InvokeBoolRpcAsync(
        string functionName,
        object args,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(args, SnakeCaseJsonOptions);
        using var req = CreateRequest(HttpMethod.Post, $"/rest/v1/rpc/{functionName}");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await SendRequiredAsync(req, ct);
        return await JsonSerializer.DeserializeAsync<bool>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct);
    }

    public static string NormalizeBaseUrl(string rawUrl)
    {
        var cleaned = DotEnvConfigurationLoader.StripWrappingQuotes(rawUrl).TrimEnd('/');
        if (cleaned.EndsWith("/rest/v1", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^"/rest/v1".Length].TrimEnd('/');
        }

        return cleaned;
    }

    public static bool IsOpaqueSupabaseApiKey(string apiKey)
    {
        var cleaned = DotEnvConfigurationLoader.StripWrappingQuotes(apiKey);
        return cleaned.StartsWith("sb_", StringComparison.OrdinalIgnoreCase);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePathAndQuery)
    {
        var baseUrl = NormalizeBaseUrl(_options.Url);
        var key = DotEnvConfigurationLoader.StripWrappingQuotes(_options.ServiceRoleKey);
        var req = new HttpRequestMessage(method, $"{baseUrl}{relativePathAndQuery}");
        req.Headers.TryAddWithoutValidation("apikey", key);
        if (!IsOpaqueSupabaseApiKey(key))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private async Task<HttpResponseMessage> SendRequiredAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var methodName = request.Method.Method;
        var pathOnly = request.RequestUri?.AbsolutePath ?? "/rest/v1";
        HttpResponseMessage resp;
        try
        {
            var client = _httpClientFactory.CreateClient("SupabaseRest");
            resp = await client.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            var safeReason = DiagnosticRedactor.Sanitize(ex.Message, _options.ServiceRoleKey);
            throw new SupabaseUpstreamException(
                upstreamStatusCode: 0,
                httpMethodName: methodName,
                endpointPath: pathOnly,
                upstreamErrorCode: "NETWORK_OR_TIMEOUT",
                redactedSummary: $"Supabase connection failed for {methodName} {pathOnly}: {safeReason}",
                innerException: ex);
        }

        if (!resp.IsSuccessStatusCode)
        {
            var statusCode = (int)resp.StatusCode;
            string? upstreamCode = null;
            string? upstreamMsg = null;
            try
            {
                var rawErr = await resp.Content.ReadAsStringAsync(ct);
                if (!string.IsNullOrWhiteSpace(rawErr))
                {
                    using var doc = JsonDocument.Parse(rawErr);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("code", out var cProp) && cProp.ValueKind == JsonValueKind.String)
                        {
                            upstreamCode = cProp.GetString();
                        }
                        if (doc.RootElement.TryGetProperty("message", out var mProp) && mProp.ValueKind == JsonValueKind.String)
                        {
                            upstreamMsg = mProp.GetString();
                        }
                    }
                }
            }
            catch
            {
                // Ignore non-JSON upstream error body parsing failures
            }
            finally
            {
                resp.Dispose();
            }

            var safeCode = DiagnosticRedactor.Sanitize(upstreamCode, _options.ServiceRoleKey);
            var safeMsg = DiagnosticRedactor.Sanitize(upstreamMsg, _options.ServiceRoleKey);
            var detailSuffix = !string.IsNullOrEmpty(safeCode) || !string.IsNullOrEmpty(safeMsg)
                ? $" (code={safeCode}, message={safeMsg})"
                : string.Empty;

            throw new SupabaseUpstreamException(
                upstreamStatusCode: statusCode,
                httpMethodName: methodName,
                endpointPath: pathOnly,
                upstreamErrorCode: string.IsNullOrEmpty(safeCode) ? null : safeCode,
                redactedSummary: $"Supabase REST request failed with HTTP {statusCode} for {methodName} {pathOnly}{detailSuffix}.");
        }

        return resp;
    }

    private static GuildWelcomeState MapRowToDomain(SupabaseWelcomeRow row)
    {
        WelcomeSettingSnapshot? applied = null;
        if (row.AppliedVersion.HasValue)
        {
            applied = new WelcomeSettingSnapshot
            {
                Version = row.AppliedVersion.Value,
                Enabled = row.AppliedEnabled ?? false,
                ChannelId = row.AppliedChannelId ?? string.Empty,
                WelcomeMessage = string.IsNullOrWhiteSpace(row.AppliedWelcomeMessage)
                    ? "Welcome {user}!"
                    : row.AppliedWelcomeMessage,
                UpdatedAtUtc = row.AppliedUpdatedAt ?? row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
                UpdatedByUserId = row.AppliedUpdatedBy ?? string.Empty
            };
        }

        WelcomeAttemptRecord? attempt = null;
        if (row.LatestVersion.HasValue)
        {
            var status = Enum.TryParse<ApplyStatus>(row.LatestStatus, ignoreCase: true, out var parsed)
                ? parsed
                : ApplyStatus.Applied;
            attempt = new WelcomeAttemptRecord
            {
                Version = row.LatestVersion.Value,
                Enabled = row.LatestEnabled ?? false,
                ChannelId = row.LatestChannelId ?? string.Empty,
                WelcomeMessage = string.IsNullOrWhiteSpace(row.LatestWelcomeMessage)
                    ? "Welcome {user}!"
                    : row.LatestWelcomeMessage,
                Status = status,
                FailureReason = row.LatestFailureReason,
                UpdatedAtUtc = row.LatestUpdatedAt ?? row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
                UpdatedByUserId = row.LatestUpdatedBy ?? string.Empty
            };
        }

        var trimmedRemoveCh = row.MemberRemoveChannel?.Trim() ?? string.Empty;
        LeaveSettingSnapshot? appliedLeave = null;
        if (row.LeaveAppliedVersion.HasValue)
        {
            var leaveEnabled = row.LeaveAppliedEnabled ?? !string.IsNullOrEmpty(row.LeaveAppliedChannelId);
            appliedLeave = new LeaveSettingSnapshot
            {
                Version = row.LeaveAppliedVersion.Value,
                Enabled = leaveEnabled,
                ChannelId = leaveEnabled ? (row.LeaveAppliedChannelId?.Trim() ?? string.Empty) : string.Empty,
                UpdatedAtUtc = row.LeaveAppliedUpdatedAt ?? row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
                UpdatedByUserId = row.LeaveAppliedUpdatedBy ?? string.Empty
            };
        }
        else if (!string.IsNullOrEmpty(trimmedRemoveCh) || (row.RemoveChannelVersion ?? 0L) > 0L)
        {
            var legacyVer = Math.Max(1L, row.RemoveChannelVersion ?? 1L);
            var legacyEnabled = !string.IsNullOrEmpty(trimmedRemoveCh);
            appliedLeave = new LeaveSettingSnapshot
            {
                Version = legacyVer,
                Enabled = legacyEnabled,
                ChannelId = legacyEnabled ? trimmedRemoveCh : string.Empty,
                UpdatedAtUtc = row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
                UpdatedByUserId = "legacy"
            };
        }

        LeaveAttemptRecord? latestLeave = null;
        if (row.LeaveLatestVersion.HasValue)
        {
            var leaveStatus = Enum.TryParse<ApplyStatus>(row.LeaveLatestStatus, ignoreCase: true, out var parsedLeave)
                ? parsedLeave
                : ApplyStatus.Applied;
            var leaveAttemptEnabled = row.LeaveLatestEnabled ?? !string.IsNullOrEmpty(row.LeaveLatestChannelId);
            latestLeave = new LeaveAttemptRecord
            {
                Version = row.LeaveLatestVersion.Value,
                Enabled = leaveAttemptEnabled,
                ChannelId = leaveAttemptEnabled ? (row.LeaveLatestChannelId?.Trim() ?? string.Empty) : string.Empty,
                Status = leaveStatus,
                FailureReason = row.LeaveLatestFailureReason,
                UpdatedAtUtc = row.LeaveLatestUpdatedAt ?? row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
                UpdatedByUserId = row.LeaveLatestUpdatedBy ?? string.Empty
            };
        }
        else if (appliedLeave is not null)
        {
            latestLeave = new LeaveAttemptRecord
            {
                Version = appliedLeave.Version,
                Enabled = appliedLeave.Enabled,
                ChannelId = appliedLeave.ChannelId,
                Status = ApplyStatus.Applied,
                UpdatedAtUtc = appliedLeave.UpdatedAtUtc,
                UpdatedByUserId = appliedLeave.UpdatedByUserId
            };
        }

        var effectiveRemoveCh = appliedLeave is not null
            ? (appliedLeave.Enabled ? appliedLeave.ChannelId : string.Empty)
            : trimmedRemoveCh;

        return new GuildWelcomeState
        {
            GuildId = row.GuildId,
            NextVersion = Math.Max(1L, row.NextVersion),
            MemberRemoveChannel = effectiveRemoveCh,
            AppliedConfig = applied,
            LatestAttempt = attempt,
            LeaveNextVersion = Math.Max(1L, row.LeaveNextVersion ?? ((appliedLeave?.Version ?? 0L) + 1L)),
            AppliedLeaveConfig = appliedLeave,
            LatestLeaveAttempt = latestLeave
        };
    }

    private static GuildMessageLogState MapMessageLogRowToDomain(SupabaseMessageLogRow row)
    {
        MessageLogSettingSnapshot? applied = null;
        if (row.AppliedVersion.HasValue)
        {
            applied = new MessageLogSettingSnapshot
            {
                Version = row.AppliedVersion.Value,
                EditChannelId = row.AppliedEditChannelId?.Trim() ?? string.Empty,
                DeleteChannelId = row.AppliedDeleteChannelId?.Trim() ?? string.Empty,
                IgnoredChannelIds = ChannelListNormalizer.Normalize(row.AppliedIgnoredChannelIds),
                UpdatedAtUtc = row.AppliedUpdatedAt ?? row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
                UpdatedByUserId = row.AppliedUpdatedBy ?? string.Empty
            };
        }

        MessageLogAttemptRecord? attempt = null;
        if (row.LatestVersion.HasValue)
        {
            var status = Enum.TryParse<ApplyStatus>(row.LatestStatus, ignoreCase: true, out var parsed)
                ? parsed
                : ApplyStatus.Applied;
            attempt = new MessageLogAttemptRecord
            {
                Version = row.LatestVersion.Value,
                EditChannelId = row.LatestEditChannelId?.Trim() ?? string.Empty,
                DeleteChannelId = row.LatestDeleteChannelId?.Trim() ?? string.Empty,
                IgnoredChannelIds = ChannelListNormalizer.Normalize(row.LatestIgnoredChannelIds),
                Status = status,
                FailureReason = row.LatestFailureReason,
                UpdatedAtUtc = row.LatestUpdatedAt ?? row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
                UpdatedByUserId = row.LatestUpdatedBy ?? string.Empty
            };
        }

        return new GuildMessageLogState
        {
            GuildId = row.GuildId,
            NextVersion = Math.Max(1L, row.NextVersion),
            AppliedConfig = applied,
            LatestAttempt = attempt
        };
    }

    private sealed class SupabaseWelcomeRow
    {
        public string GuildId { get; set; } = string.Empty;
        public long NextVersion { get; set; } = 1;
        public long? AppliedVersion { get; set; }
        public bool? AppliedEnabled { get; set; }
        public string? AppliedChannelId { get; set; }
        public string? AppliedWelcomeMessage { get; set; }
        public DateTimeOffset? AppliedUpdatedAt { get; set; }
        public string? AppliedUpdatedBy { get; set; }
        public string? MemberRemoveChannel { get; set; }
        public long? RemoveChannelVersion { get; set; }
        public long? LatestVersion { get; set; }
        public bool? LatestEnabled { get; set; }
        public string? LatestChannelId { get; set; }
        public string? LatestWelcomeMessage { get; set; }
        public string? LatestStatus { get; set; }
        public string? LatestFailureReason { get; set; }
        public DateTimeOffset? LatestUpdatedAt { get; set; }
        public string? LatestUpdatedBy { get; set; }
        public long? LeaveNextVersion { get; set; }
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
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    private sealed class SupabaseMessageLogRow
    {
        public string GuildId { get; set; } = string.Empty;
        public long NextVersion { get; set; } = 1;
        public long? AppliedVersion { get; set; }
        public string? AppliedEditChannelId { get; set; }
        public string? AppliedDeleteChannelId { get; set; }
        public List<string>? AppliedIgnoredChannelIds { get; set; }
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
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    private sealed class SupabaseFailureInsertRow
    {
        public DateTimeOffset OccurredAt { get; set; }
        public string GuildId { get; set; } = string.Empty;
        public string GuildName { get; set; } = string.Empty;
        public long? Version { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    private static GuildTicketSettingsState MapTicketSettingsRowToDomain(SupabaseTicketSettingsRow row)
    {
        var rawCats = (row.Categories ?? [])
            .Select(c => new TicketCategoryDto
            {
                CategoryId = c.CategoryId ?? string.Empty,
                Name = c.Name ?? string.Empty,
                Description = c.Description ?? string.Empty,
                Enabled = c.Enabled ?? true,
                SortOrder = c.SortOrder ?? 1
            });

        return new GuildTicketSettingsState
        {
            GuildId = row.GuildId,
            PanelLocale = TicketCategoryListNormalizer.NormalizePanelLocale(row.PanelLocale),
            PanelTitle = row.PanelTitle?.Trim() ?? string.Empty,
            PanelDescription = row.PanelDescription?.Trim() ?? string.Empty,
            PanelChannelId = row.PanelChannelId?.Trim() ?? string.Empty,
            OpenCategoryId = row.OpenCategoryId?.Trim() ?? string.Empty,
            ArchiveCategoryId = row.ArchiveCategoryId?.Trim() ?? string.Empty,
            SupportRoleIds = ChannelListNormalizer.Normalize(row.SupportRoleIds),
            Categories = TicketCategoryListNormalizer.Normalize(rawCats),
            SettingsVersion = Math.Max(1L, row.SettingsVersion ?? 1L),
            SettingsUpdatedAtUtc = row.SettingsUpdatedAt ?? row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
            SettingsUpdatedByUserId = row.SettingsUpdatedBy ?? string.Empty,
            NextPublishVersion = Math.Max(1L, row.NextPublishVersion ?? 1L),
            PublishVersion = row.PublishVersion,
            PublishStatus = row.PublishStatus,
            PublishFailureReason = row.PublishFailureReason,
            PublishUpdatedAtUtc = row.PublishUpdatedAt,
            PublishUpdatedByUserId = row.PublishUpdatedBy,
            PublishedChannelId = row.PublishedChannelId?.Trim() ?? string.Empty,
            PublishedMessageId = row.PublishedMessageId?.Trim() ?? string.Empty,
            PublishedVersion = row.PublishedVersion,
            PublishedAtUtc = row.PublishedAt,
            NextTicketNumber = Math.Max(1L, row.NextTicketNumber ?? 1L)
        };
    }

    private static GuildTicketRecord MapTicketRowToDomain(SupabaseTicketRow row)
    {
        return new GuildTicketRecord
        {
            Id = row.Id,
            GuildId = row.GuildId ?? string.Empty,
            TicketNumber = Math.Max(1L, row.TicketNumber),
            RequesterUserId = row.RequesterUserId ?? string.Empty,
            RequesterDisplayName = row.RequesterDisplayName ?? string.Empty,
            CategoryId = row.CategoryId ?? string.Empty,
            CategoryName = row.CategoryName ?? string.Empty,
            Status = string.IsNullOrWhiteSpace(row.Status) ? "Open" : row.Status!,
            ChannelId = row.ChannelId?.Trim() ?? string.Empty,
            ControlMessageId = row.ControlMessageId?.Trim() ?? string.Empty,
            ChannelExists = row.ChannelExists ?? true,
            ClaimedByUserId = row.ClaimedByUserId,
            ClaimedByDisplayName = row.ClaimedByDisplayName,
            ClaimedAtUtc = row.ClaimedAt,
            ClosedByUserId = row.ClosedByUserId,
            ClosedByDisplayName = row.ClosedByDisplayName,
            ClosedAtUtc = row.ClosedAt,
            LastError = row.LastError,
            CreatedAtUtc = row.CreatedAt ?? DateTimeOffset.UnixEpoch,
            UpdatedAtUtc = row.UpdatedAt ?? row.CreatedAt ?? DateTimeOffset.UnixEpoch
        };
    }

    private sealed class SupabaseTicketCategoryItem
    {
        public string? CategoryId { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public bool? Enabled { get; set; }
        public int? SortOrder { get; set; }
    }

    private sealed class SupabaseTicketSettingsRow
    {
        public string GuildId { get; set; } = string.Empty;
        public string? PanelLocale { get; set; }
        public string? PanelTitle { get; set; }
        public string? PanelDescription { get; set; }
        public string? PanelChannelId { get; set; }
        public string? OpenCategoryId { get; set; }
        public string? ArchiveCategoryId { get; set; }
        public List<string>? SupportRoleIds { get; set; }
        public List<SupabaseTicketCategoryItem>? Categories { get; set; }
        public long? SettingsVersion { get; set; }
        public DateTimeOffset? SettingsUpdatedAt { get; set; }
        public string? SettingsUpdatedBy { get; set; }
        public long? NextPublishVersion { get; set; }
        public long? PublishVersion { get; set; }
        public string? PublishStatus { get; set; }
        public string? PublishFailureReason { get; set; }
        public DateTimeOffset? PublishUpdatedAt { get; set; }
        public string? PublishUpdatedBy { get; set; }
        public string? PublishedChannelId { get; set; }
        public string? PublishedMessageId { get; set; }
        public long? PublishedVersion { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public long? NextTicketNumber { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    private sealed class SupabaseTicketRow
    {
        public long Id { get; set; }
        public string? GuildId { get; set; }
        public long TicketNumber { get; set; }
        public string? RequesterUserId { get; set; }
        public string? RequesterDisplayName { get; set; }
        public string? CategoryId { get; set; }
        public string? CategoryName { get; set; }
        public string? Status { get; set; }
        public string? ChannelId { get; set; }
        public string? ControlMessageId { get; set; }
        public bool? ChannelExists { get; set; }
        public string? ClaimedByUserId { get; set; }
        public string? ClaimedByDisplayName { get; set; }
        public DateTimeOffset? ClaimedAt { get; set; }
        public string? ClosedByUserId { get; set; }
        public string? ClosedByDisplayName { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? LastError { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
    }
}

/// <summary>
/// Local JSON file persistence fallback used when Supabase credentials are not configured.
/// Mirrors the same atomic state transition guards under an in-process lock.
/// </summary>
public sealed class FileWelcomePersistenceBackend : IWelcomePersistenceBackend
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly string _stateFilePath;

    public FileWelcomePersistenceBackend(IOptions<PortalRuntimeOptions> options, IWebHostEnvironment env)
    {
        var raw = options.Value.StateFilePath;
        _stateFilePath = Path.IsPathRooted(raw)
            ? raw
            : Path.GetFullPath(Path.Combine(env.ContentRootPath, raw));
    }

    public string BackendKind => "LocalFile";

    public async Task<PortalRuntimeMetadata> ReadRuntimeMetadataAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadStrictUnlockedAsync(ct);
            return new PortalRuntimeMetadata
            {
                LastHeartbeatUtc = state.LastHeartbeatUtc,
                BotIsConnected = state.BotIsConnected,
                BotTag = state.BotTag,
                Guilds = state.Guilds
            };
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task WriteRuntimeMetadataAsync(PortalRuntimeMetadata metadata, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            state.LastHeartbeatUtc = metadata.LastHeartbeatUtc;
            state.BotIsConnected = metadata.BotIsConnected;
            state.BotTag = metadata.BotTag;
            state.Guilds = metadata.Guilds;
            await SaveAtomicUnlockedAsync(state, ct);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<Dictionary<string, GuildWelcomeState>> GetAllGuildStatesAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            return new Dictionary<string, GuildWelcomeState>(state.WelcomeStates, StringComparer.Ordinal);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildWelcomeState?> GetGuildStateAsync(string guildId, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            return state.WelcomeStates.TryGetValue(guildId, out var found) ? found : null;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildWelcomeState> SeedGuildIfAbsentAsync(
        string guildId,
        InitialWelcomeSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            var trimmedSeedRemove = seed.RemoveChannelId?.Trim() ?? string.Empty;

            if (!state.WelcomeStates.TryGetValue(guildId, out var existing) ||
                (existing.AppliedConfig is null && existing.LatestAttempt is null))
            {
                var initialVersion = Math.Max(1L, seed.AppliedVersion ?? 1L);
                var msg = string.IsNullOrWhiteSpace(seed.WelcomeMessage) ? "Welcome {user}!" : seed.WelcomeMessage;
                var rem = !string.IsNullOrWhiteSpace(existing?.MemberRemoveChannel)
                    ? existing!.MemberRemoveChannel
                    : trimmedSeedRemove;

                var leaveApplied = existing?.AppliedLeaveConfig;
                var leaveLatest = existing?.LatestLeaveAttempt;
                var leaveNext = existing?.LeaveNextVersion ?? 1L;
                if (leaveApplied is null && leaveLatest is null && (!string.IsNullOrEmpty(rem) || seed.LeaveAppliedVersion.HasValue))
                {
                    var lv = Math.Max(1L, seed.LeaveAppliedVersion ?? 1L);
                    var le = !string.IsNullOrEmpty(rem);
                    leaveApplied = new LeaveSettingSnapshot
                    {
                        Version = lv,
                        Enabled = le,
                        ChannelId = le ? rem : string.Empty,
                        UpdatedAtUtc = nowUtc,
                        UpdatedByUserId = "bot-seed"
                    };
                    leaveLatest = new LeaveAttemptRecord
                    {
                        Version = lv,
                        Enabled = le,
                        ChannelId = le ? rem : string.Empty,
                        Status = ApplyStatus.Applied,
                        UpdatedAtUtc = nowUtc,
                        UpdatedByUserId = "bot-seed"
                    };
                    leaveNext = Math.Max(leaveNext, lv + 1);
                }

                var created = new GuildWelcomeState
                {
                    GuildId = guildId,
                    NextVersion = Math.Max(existing?.NextVersion ?? 1L, initialVersion + 1),
                    MemberRemoveChannel = rem,
                    AppliedConfig = new WelcomeSettingSnapshot
                    {
                        Version = initialVersion,
                        Enabled = seed.Enabled,
                        ChannelId = seed.Enabled ? (seed.ChannelId ?? string.Empty) : string.Empty,
                        WelcomeMessage = msg,
                        UpdatedAtUtc = nowUtc,
                        UpdatedByUserId = "bot-seed"
                    },
                    LatestAttempt = new WelcomeAttemptRecord
                    {
                        Version = initialVersion,
                        Enabled = seed.Enabled,
                        ChannelId = seed.Enabled ? (seed.ChannelId ?? string.Empty) : string.Empty,
                        WelcomeMessage = msg,
                        Status = ApplyStatus.Applied,
                        UpdatedAtUtc = nowUtc,
                        UpdatedByUserId = "bot-seed"
                    },
                    LeaveNextVersion = leaveNext,
                    AppliedLeaveConfig = leaveApplied,
                    LatestLeaveAttempt = leaveLatest
                };
                state.WelcomeStates[guildId] = created;
                await SaveAtomicUnlockedAsync(state, ct);
                return created;
            }

            if (string.IsNullOrWhiteSpace(existing.MemberRemoveChannel) &&
                existing.AppliedLeaveConfig is null &&
                existing.LatestLeaveAttempt is null &&
                !string.IsNullOrWhiteSpace(trimmedSeedRemove))
            {
                var lv = Math.Max(1L, seed.LeaveAppliedVersion ?? 1L);
                existing.MemberRemoveChannel = trimmedSeedRemove;
                existing.LeaveNextVersion = Math.Max(existing.LeaveNextVersion, lv + 1);
                existing.AppliedLeaveConfig = new LeaveSettingSnapshot
                {
                    Version = lv,
                    Enabled = true,
                    ChannelId = trimmedSeedRemove,
                    UpdatedAtUtc = nowUtc,
                    UpdatedByUserId = "bot-seed"
                };
                existing.LatestLeaveAttempt = new LeaveAttemptRecord
                {
                    Version = lv,
                    Enabled = true,
                    ChannelId = trimmedSeedRemove,
                    Status = ApplyStatus.Applied,
                    UpdatedAtUtc = nowUtc,
                    UpdatedByUserId = "bot-seed"
                };
                await SaveAtomicUnlockedAsync(state, ct);
            }

            return existing;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildWelcomeState?> AdoptNewerBotSlashVersionAsync(
        string guildId,
        InitialWelcomeSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        if (!seed.AppliedVersion.HasValue || seed.AppliedVersion.Value <= 0)
        {
            return null;
        }

        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.WelcomeStates.TryGetValue(guildId, out var existing))
            {
                return null;
            }

            if (existing.LatestAttempt is { Status: ApplyStatus.Pending })
            {
                return existing;
            }

            var currentHighest = Math.Max(
                existing.AppliedConfig?.Version ?? 0L,
                existing.LatestAttempt?.Version ?? 0L);

            if (seed.AppliedVersion.Value <= currentHighest)
            {
                return existing;
            }

            var newVersion = Math.Max(seed.AppliedVersion.Value, existing.NextVersion);
            var incomingMsg = string.IsNullOrWhiteSpace(seed.WelcomeMessage)
                ? (existing.AppliedConfig?.WelcomeMessage ?? "Welcome {user}!")
                : seed.WelcomeMessage;
            var incomingCh = seed.Enabled ? (seed.ChannelId ?? string.Empty) : string.Empty;

            existing.NextVersion = newVersion + 1;
            existing.AppliedConfig = new WelcomeSettingSnapshot
            {
                Version = newVersion,
                Enabled = seed.Enabled,
                ChannelId = incomingCh,
                WelcomeMessage = incomingMsg,
                UpdatedAtUtc = nowUtc,
                UpdatedByUserId = "discord-slash"
            };
            existing.LatestAttempt = new WelcomeAttemptRecord
            {
                Version = newVersion,
                Enabled = seed.Enabled,
                ChannelId = incomingCh,
                WelcomeMessage = incomingMsg,
                Status = ApplyStatus.Applied,
                UpdatedAtUtc = nowUtc,
                UpdatedByUserId = "discord-slash"
            };

            await SaveAtomicUnlockedAsync(state, ct);
            return existing;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildWelcomeState?> AdoptNewerBotLeaveVersionAsync(
        string guildId,
        InitialWelcomeSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        if (!seed.LeaveAppliedVersion.HasValue || seed.LeaveAppliedVersion.Value <= 0)
        {
            return null;
        }

        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.WelcomeStates.TryGetValue(guildId, out var existing))
            {
                existing = new GuildWelcomeState { GuildId = guildId, NextVersion = 1, LeaveNextVersion = 1 };
                state.WelcomeStates[guildId] = existing;
            }

            if (existing.LatestLeaveAttempt is { Status: ApplyStatus.Pending })
            {
                return existing;
            }

            var currentHighest = Math.Max(
                existing.AppliedLeaveConfig?.Version ?? 0L,
                existing.LatestLeaveAttempt?.Version ?? 0L);

            if (seed.LeaveAppliedVersion.Value <= currentHighest)
            {
                return existing;
            }

            var newVer = Math.Max(seed.LeaveAppliedVersion.Value, existing.LeaveNextVersion);
            var cleanRem = seed.RemoveChannelId?.Trim() ?? string.Empty;
            var enabled = !string.IsNullOrEmpty(cleanRem);

            existing.LeaveNextVersion = newVer + 1;
            existing.MemberRemoveChannel = cleanRem;
            existing.AppliedLeaveConfig = new LeaveSettingSnapshot
            {
                Version = newVer,
                Enabled = enabled,
                ChannelId = cleanRem,
                UpdatedAtUtc = nowUtc,
                UpdatedByUserId = "discord-slash"
            };
            existing.LatestLeaveAttempt = new LeaveAttemptRecord
            {
                Version = newVer,
                Enabled = enabled,
                ChannelId = cleanRem,
                Status = ApplyStatus.Applied,
                UpdatedAtUtc = nowUtc,
                UpdatedByUserId = "discord-slash"
            };

            await SaveAtomicUnlockedAsync(state, ct);
            return existing;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildWelcomeState> SavePendingWelcomeAtomicAsync(
        string guildId,
        bool enabled,
        string channelId,
        string welcomeMessage,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.WelcomeStates.TryGetValue(guildId, out var welcomeState))
            {
                welcomeState = new GuildWelcomeState
                {
                    GuildId = guildId,
                    NextVersion = 1,
                    LeaveNextVersion = 1
                };
                state.WelcomeStates[guildId] = welcomeState;
            }

            var version = Math.Max(
                welcomeState.NextVersion,
                Math.Max(welcomeState.LatestAttempt?.Version ?? 0L, welcomeState.AppliedConfig?.Version ?? 0L) + 1);
            welcomeState.NextVersion = version + 1;

            var normalizedMessage = string.IsNullOrWhiteSpace(welcomeMessage)
                ? (welcomeState.AppliedConfig?.WelcomeMessage ?? "Welcome {user}!")
                : welcomeMessage.Trim();
            var normalizedChannel = enabled ? channelId.Trim() : string.Empty;

            welcomeState.LatestAttempt = new WelcomeAttemptRecord
            {
                Version = version,
                Enabled = enabled,
                ChannelId = normalizedChannel,
                WelcomeMessage = normalizedMessage,
                Status = ApplyStatus.Pending,
                FailureReason = null,
                UpdatedAtUtc = nowUtc,
                UpdatedByUserId = updatedByUserId
            };

            await SaveAtomicUnlockedAsync(state, ct);
            return welcomeState;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<bool> AckWelcomeVersionAtomicAsync(
        string guildId,
        long version,
        bool success,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.WelcomeStates.TryGetValue(guildId, out var welcomeState) ||
                welcomeState.LatestAttempt is null ||
                welcomeState.LatestAttempt.Version != version ||
                welcomeState.LatestAttempt.Status != ApplyStatus.Pending)
            {
                return false;
            }

            var attempt = welcomeState.LatestAttempt;
            if (success)
            {
                attempt.Status = ApplyStatus.Applied;
                attempt.FailureReason = null;
                attempt.UpdatedAtUtc = nowUtc;

                welcomeState.AppliedConfig = new WelcomeSettingSnapshot
                {
                    Version = attempt.Version,
                    Enabled = attempt.Enabled,
                    ChannelId = attempt.ChannelId,
                    WelcomeMessage = attempt.WelcomeMessage,
                    UpdatedAtUtc = nowUtc,
                    UpdatedByUserId = attempt.UpdatedByUserId
                };
            }
            else
            {
                attempt.Status = ApplyStatus.Failed;
                attempt.FailureReason = string.IsNullOrWhiteSpace(failureReason)
                    ? "Bot 套用設定時回報未知錯誤"
                    : failureReason.Trim();
                attempt.UpdatedAtUtc = nowUtc;
            }

            await SaveAtomicUnlockedAsync(state, ct);
            return true;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildWelcomeState> SavePendingLeaveAtomicAsync(
        string guildId,
        bool enabled,
        string channelId,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.WelcomeStates.TryGetValue(guildId, out var welcomeState))
            {
                welcomeState = new GuildWelcomeState
                {
                    GuildId = guildId,
                    NextVersion = 1,
                    LeaveNextVersion = 1
                };
                state.WelcomeStates[guildId] = welcomeState;
            }

            var version = Math.Max(
                welcomeState.LeaveNextVersion,
                Math.Max(welcomeState.LatestLeaveAttempt?.Version ?? 0L, welcomeState.AppliedLeaveConfig?.Version ?? 0L) + 1);
            welcomeState.LeaveNextVersion = version + 1;

            var normalizedChannel = enabled ? channelId.Trim() : string.Empty;
            welcomeState.LatestLeaveAttempt = new LeaveAttemptRecord
            {
                Version = version,
                Enabled = enabled,
                ChannelId = normalizedChannel,
                Status = ApplyStatus.Pending,
                FailureReason = null,
                UpdatedAtUtc = nowUtc,
                UpdatedByUserId = updatedByUserId
            };

            await SaveAtomicUnlockedAsync(state, ct);
            return welcomeState;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<bool> AckLeaveVersionAtomicAsync(
        string guildId,
        long version,
        bool success,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.WelcomeStates.TryGetValue(guildId, out var welcomeState) ||
                welcomeState.LatestLeaveAttempt is null ||
                welcomeState.LatestLeaveAttempt.Version != version ||
                welcomeState.LatestLeaveAttempt.Status != ApplyStatus.Pending)
            {
                return false;
            }

            var attempt = welcomeState.LatestLeaveAttempt;
            if (success)
            {
                var activeCh = attempt.Enabled ? attempt.ChannelId : string.Empty;
                attempt.Status = ApplyStatus.Applied;
                attempt.FailureReason = null;
                attempt.UpdatedAtUtc = nowUtc;

                welcomeState.MemberRemoveChannel = activeCh;
                welcomeState.AppliedLeaveConfig = new LeaveSettingSnapshot
                {
                    Version = attempt.Version,
                    Enabled = attempt.Enabled,
                    ChannelId = activeCh,
                    UpdatedAtUtc = nowUtc,
                    UpdatedByUserId = attempt.UpdatedByUserId
                };
            }
            else
            {
                attempt.Status = ApplyStatus.Failed;
                attempt.FailureReason = string.IsNullOrWhiteSpace(failureReason)
                    ? "Bot 套用離開通知設定時回報未知錯誤"
                    : failureReason.Trim();
                attempt.UpdatedAtUtc = nowUtc;
            }

            await SaveAtomicUnlockedAsync(state, ct);
            return true;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<Dictionary<string, GuildMessageLogState>> GetAllMessageLogStatesAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            return new Dictionary<string, GuildMessageLogState>(state.MessageLogStates, StringComparer.Ordinal);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildMessageLogState?> GetMessageLogStateAsync(string guildId, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            return state.MessageLogStates.TryGetValue(guildId, out var found) ? found : null;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildMessageLogState> SeedMessageLogIfAbsentAsync(
        string guildId,
        InitialMessageLogSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.MessageLogStates.TryGetValue(guildId, out var existing) ||
                (existing.AppliedConfig is null && existing.LatestAttempt is null))
            {
                var ver = Math.Max(1L, seed.AppliedVersion ?? 1L);
                var editCh = seed.EditChannelId?.Trim() ?? string.Empty;
                var delCh = seed.DeleteChannelId?.Trim() ?? string.Empty;
                var ignored = ChannelListNormalizer.Normalize(seed.IgnoredChannelIds);

                var created = new GuildMessageLogState
                {
                    GuildId = guildId,
                    NextVersion = Math.Max(existing?.NextVersion ?? 1L, ver + 1),
                    AppliedConfig = new MessageLogSettingSnapshot
                    {
                        Version = ver,
                        EditChannelId = editCh,
                        DeleteChannelId = delCh,
                        IgnoredChannelIds = ignored,
                        UpdatedAtUtc = nowUtc,
                        UpdatedByUserId = "bot-seed"
                    },
                    LatestAttempt = new MessageLogAttemptRecord
                    {
                        Version = ver,
                        EditChannelId = editCh,
                        DeleteChannelId = delCh,
                        IgnoredChannelIds = [..ignored],
                        Status = ApplyStatus.Applied,
                        UpdatedAtUtc = nowUtc,
                        UpdatedByUserId = "bot-seed"
                    }
                };
                state.MessageLogStates[guildId] = created;
                await SaveAtomicUnlockedAsync(state, ct);
                return created;
            }

            return existing;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildMessageLogState?> AdoptNewerBotMessageLogVersionAsync(
        string guildId,
        InitialMessageLogSeed seed,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        if (!seed.AppliedVersion.HasValue || seed.AppliedVersion.Value <= 0)
        {
            return null;
        }

        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.MessageLogStates.TryGetValue(guildId, out var existing))
            {
                existing = new GuildMessageLogState { GuildId = guildId, NextVersion = 1 };
                state.MessageLogStates[guildId] = existing;
            }

            if (existing.LatestAttempt is { Status: ApplyStatus.Pending })
            {
                return existing;
            }

            var currentHighest = Math.Max(
                existing.AppliedConfig?.Version ?? 0L,
                existing.LatestAttempt?.Version ?? 0L);

            if (seed.AppliedVersion.Value <= currentHighest)
            {
                return existing;
            }

            var newVer = Math.Max(seed.AppliedVersion.Value, existing.NextVersion);
            var editCh = seed.EditChannelId?.Trim() ?? string.Empty;
            var delCh = seed.DeleteChannelId?.Trim() ?? string.Empty;
            var ignored = ChannelListNormalizer.Normalize(seed.IgnoredChannelIds);

            existing.NextVersion = newVer + 1;
            existing.AppliedConfig = new MessageLogSettingSnapshot
            {
                Version = newVer,
                EditChannelId = editCh,
                DeleteChannelId = delCh,
                IgnoredChannelIds = ignored,
                UpdatedAtUtc = nowUtc,
                UpdatedByUserId = "discord-slash"
            };
            existing.LatestAttempt = new MessageLogAttemptRecord
            {
                Version = newVer,
                EditChannelId = editCh,
                DeleteChannelId = delCh,
                IgnoredChannelIds = [..ignored],
                Status = ApplyStatus.Applied,
                UpdatedAtUtc = nowUtc,
                UpdatedByUserId = "discord-slash"
            };

            await SaveAtomicUnlockedAsync(state, ct);
            return existing;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildMessageLogState> SavePendingMessageLogAtomicAsync(
        string guildId,
        string editChannelId,
        string deleteChannelId,
        IReadOnlyList<string> ignoredChannelIds,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.MessageLogStates.TryGetValue(guildId, out var msgState))
            {
                msgState = new GuildMessageLogState
                {
                    GuildId = guildId,
                    NextVersion = 1
                };
                state.MessageLogStates[guildId] = msgState;
            }

            var version = Math.Max(
                msgState.NextVersion,
                Math.Max(msgState.LatestAttempt?.Version ?? 0L, msgState.AppliedConfig?.Version ?? 0L) + 1);
            msgState.NextVersion = version + 1;

            msgState.LatestAttempt = new MessageLogAttemptRecord
            {
                Version = version,
                EditChannelId = editChannelId?.Trim() ?? string.Empty,
                DeleteChannelId = deleteChannelId?.Trim() ?? string.Empty,
                IgnoredChannelIds = ChannelListNormalizer.Normalize(ignoredChannelIds),
                Status = ApplyStatus.Pending,
                FailureReason = null,
                UpdatedAtUtc = nowUtc,
                UpdatedByUserId = updatedByUserId
            };

            await SaveAtomicUnlockedAsync(state, ct);
            return msgState;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<bool> AckMessageLogVersionAtomicAsync(
        string guildId,
        long version,
        bool success,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.MessageLogStates.TryGetValue(guildId, out var msgState) ||
                msgState.LatestAttempt is null ||
                msgState.LatestAttempt.Version != version ||
                msgState.LatestAttempt.Status != ApplyStatus.Pending)
            {
                return false;
            }

            var attempt = msgState.LatestAttempt;
            if (success)
            {
                attempt.Status = ApplyStatus.Applied;
                attempt.FailureReason = null;
                attempt.UpdatedAtUtc = nowUtc;

                msgState.AppliedConfig = new MessageLogSettingSnapshot
                {
                    Version = attempt.Version,
                    EditChannelId = attempt.EditChannelId,
                    DeleteChannelId = attempt.DeleteChannelId,
                    IgnoredChannelIds = ChannelListNormalizer.Normalize(attempt.IgnoredChannelIds),
                    UpdatedAtUtc = nowUtc,
                    UpdatedByUserId = attempt.UpdatedByUserId
                };
            }
            else
            {
                attempt.Status = ApplyStatus.Failed;
                attempt.FailureReason = string.IsNullOrWhiteSpace(failureReason)
                    ? "Bot 套用訊息紀錄設定時回報未知錯誤"
                    : failureReason.Trim();
                attempt.UpdatedAtUtc = nowUtc;
            }

            await SaveAtomicUnlockedAsync(state, ct);
            return true;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task AppendFailureAsync(ApplyFailureEntry entry, int maxRecords, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            state.RecentFailures.Add(entry);
            var cap = Math.Max(10, maxRecords);
            if (state.RecentFailures.Count > cap)
            {
                state.RecentFailures = state.RecentFailures
                    .OrderByDescending(f => f.TimestampUtc)
                    .Take(cap)
                    .ToList();
            }
            await SaveAtomicUnlockedAsync(state, ct);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<IReadOnlyList<ApplyFailureEntry>> GetRecentFailuresAsync(int limit, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadStrictUnlockedAsync(ct);
            return state.RecentFailures
                .OrderByDescending(f => f.TimestampUtc)
                .Take(Math.Max(1, limit))
                .ToList();
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<Dictionary<string, GuildTicketSettingsState>> GetAllTicketSettingsStatesAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            return new Dictionary<string, GuildTicketSettingsState>(state.TicketSettingsStates, StringComparer.Ordinal);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildTicketSettingsState?> GetTicketSettingsStateAsync(string guildId, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            return state.TicketSettingsStates.TryGetValue(guildId, out var found) ? found : null;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildTicketSettingsState> SaveTicketSettingsAtomicAsync(
        string guildId,
        SaveTicketSettingsRequest request,
        string updatedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.TicketSettingsStates.TryGetValue(guildId, out var existing))
            {
                existing = new GuildTicketSettingsState
                {
                    GuildId = guildId,
                    SettingsVersion = 0,
                    NextPublishVersion = 1,
                    NextTicketNumber = 1
                };
                state.TicketSettingsStates[guildId] = existing;
            }

            existing.PanelLocale = TicketCategoryListNormalizer.NormalizePanelLocale(request.PanelLocale);
            var title = request.PanelTitle?.Trim() ?? string.Empty;
            var desc = request.PanelDescription?.Trim() ?? string.Empty;
            existing.PanelTitle = title.Length > 120 ? title[..120] : title;
            existing.PanelDescription = desc.Length > 2000 ? desc[..2000] : desc;
            existing.PanelChannelId = request.PanelChannelId?.Trim() ?? string.Empty;
            existing.OpenCategoryId = request.OpenCategoryId?.Trim() ?? string.Empty;
            existing.ArchiveCategoryId = request.ArchiveCategoryId?.Trim() ?? string.Empty;
            existing.SupportRoleIds = ChannelListNormalizer.Normalize(request.SupportRoleIds);
            existing.Categories = TicketCategoryListNormalizer.Normalize(request.Categories);
            existing.SettingsVersion = Math.Max(1L, existing.SettingsVersion + 1L);
            existing.SettingsUpdatedAtUtc = nowUtc;
            existing.SettingsUpdatedByUserId = updatedByUserId;

            await SaveAtomicUnlockedAsync(state, ct);
            return existing;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildTicketSettingsState> RequestTicketPanelPublishAtomicAsync(
        string guildId,
        string requestedByUserId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.TicketSettingsStates.TryGetValue(guildId, out var existing))
            {
                throw new InvalidOperationException($"Ticket settings not configured for guild {guildId}.");
            }

            var pVer = Math.Max(
                existing.NextPublishVersion,
                Math.Max(existing.PublishVersion ?? 0L, existing.PublishedVersion ?? 0L) + 1L);
            existing.NextPublishVersion = pVer + 1L;
            existing.PublishVersion = pVer;
            existing.PublishStatus = "Pending";
            existing.PublishFailureReason = null;
            existing.PublishUpdatedAtUtc = nowUtc;
            existing.PublishUpdatedByUserId = requestedByUserId;

            await SaveAtomicUnlockedAsync(state, ct);
            return existing;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<bool> AckTicketPanelPublishAtomicAsync(
        string guildId,
        long publishVersion,
        bool success,
        string? channelId,
        string? messageId,
        string? failureReason,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            if (!state.TicketSettingsStates.TryGetValue(guildId, out var existing) ||
                existing.PublishVersion != publishVersion ||
                !string.Equals(existing.PublishStatus, "Pending", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (success)
            {
                existing.PublishStatus = "Published";
                existing.PublishFailureReason = null;
                existing.PublishUpdatedAtUtc = nowUtc;
                existing.PublishedChannelId = channelId?.Trim() ?? string.Empty;
                existing.PublishedMessageId = messageId?.Trim() ?? string.Empty;
                existing.PublishedVersion = publishVersion;
                existing.PublishedAtUtc = nowUtc;
            }
            else
            {
                existing.PublishStatus = "Failed";
                existing.PublishFailureReason = string.IsNullOrWhiteSpace(failureReason)
                    ? "Bot 發布工單面板時回報未知錯誤"
                    : failureReason.Trim();
                existing.PublishUpdatedAtUtc = nowUtc;
            }

            await SaveAtomicUnlockedAsync(state, ct);
            return true;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<IReadOnlyList<GuildTicketRecord>> GetGuildTicketsAsync(
        string guildId,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            return state.Tickets
                .Where(t => string.Equals(t.GuildId, guildId, StringComparison.Ordinal))
                .OrderByDescending(t => t.TicketNumber)
                .ToList();
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<GuildTicketRecord?> GetTicketByIdAsync(
        long ticketId,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            return state.Tickets.FirstOrDefault(t => t.Id == ticketId);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<int> SyncTicketChannelPresenceAtomicAsync(
        string guildId,
        IReadOnlyList<string> liveChannelIds,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            var liveSet = new HashSet<string>(ChannelListNormalizer.Normalize(liveChannelIds), StringComparer.Ordinal);
            var updated = 0;
            foreach (var t in state.Tickets)
            {
                if (!string.Equals(t.GuildId, guildId, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(t.ChannelId))
                {
                    continue;
                }
                var exists = liveSet.Contains(t.ChannelId.Trim());
                if (t.ChannelExists != exists)
                {
                    t.ChannelExists = exists;
                    t.UpdatedAtUtc = nowUtc;
                    updated++;
                }
            }

            if (updated > 0)
            {
                await SaveAtomicUnlockedAsync(state, ct);
            }

            return updated;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task UpsertTicketRecordAsync(GuildTicketRecord record, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var state = await LoadOrCreateUnlockedAsync(ct);
            var idx = state.Tickets.FindIndex(t => t.Id == record.Id);
            if (idx >= 0)
            {
                state.Tickets[idx] = record;
            }
            else
            {
                if (record.Id <= 0)
                {
                    record.Id = state.Tickets.Count == 0 ? 1L : state.Tickets.Max(t => t.Id) + 1L;
                }
                state.Tickets.Add(record);
            }
            await SaveAtomicUnlockedAsync(state, ct);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private async Task<PortalPersistentState> LoadOrCreateUnlockedAsync(CancellationToken ct)
    {
        try
        {
            return await LoadStrictUnlockedAsync(ct);
        }
        catch
        {
            return new PortalPersistentState();
        }
    }

    private async Task<PortalPersistentState> LoadStrictUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_stateFilePath))
        {
            return new PortalPersistentState();
        }

        var json = await File.ReadAllTextAsync(_stateFilePath, Encoding.UTF8, ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new PortalPersistentState();
        }

        return JsonSerializer.Deserialize<PortalPersistentState>(json, JsonOptions)
               ?? new PortalPersistentState();
    }

    private async Task SaveAtomicUnlockedAsync(PortalPersistentState state, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(_stateFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempFile = $"{_stateFilePath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(state, JsonOptions);
        await File.WriteAllTextAsync(tempFile, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        File.Move(tempFile, _stateFilePath, overwrite: true);
    }
}
