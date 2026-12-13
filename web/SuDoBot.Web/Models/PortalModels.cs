using System.Text.Json.Serialization;

namespace SuDoBot.Web.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ApplyStatus
{
    Pending,
    Applied,
    Failed
}

public static class ApplyStatusFormatter
{
    public static string ToDisplayText(ApplyStatus status) => status switch
    {
        ApplyStatus.Pending => "等待套用",
        ApplyStatus.Applied => "已套用",
        ApplyStatus.Failed => "套用失敗",
        _ => "未知"
    };
}

public sealed class GuildChannelInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool CanSendWelcomeMessage { get; set; }
}

public sealed class InitialWelcomeSeed
{
    public bool Enabled { get; set; }
    public string ChannelId { get; set; } = string.Empty;
    public string RemoveChannelId { get; set; } = string.Empty;
    public string WelcomeMessage { get; set; } = "Welcome {user}!";
    public long? AppliedVersion { get; set; }
}

public sealed class BotGuildSnapshot
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int MemberCount { get; set; }
    public List<GuildChannelInfo> Channels { get; set; } = [];
    public InitialWelcomeSeed? ActiveWelcome { get; set; }
}

public sealed class WelcomeSettingSnapshot
{
    public long Version { get; set; }
    public bool Enabled { get; set; }
    public string ChannelId { get; set; } = string.Empty;
    public string WelcomeMessage { get; set; } = "Welcome {user}!";
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public string UpdatedByUserId { get; set; } = string.Empty;
}

public sealed class WelcomeAttemptRecord
{
    public long Version { get; set; }
    public bool Enabled { get; set; }
    public string ChannelId { get; set; } = string.Empty;
    public string WelcomeMessage { get; set; } = "Welcome {user}!";
    public ApplyStatus Status { get; set; } = ApplyStatus.Pending;
    public string? FailureReason { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public string UpdatedByUserId { get; set; } = string.Empty;
}

public sealed class GuildWelcomeState
{
    public string GuildId { get; set; } = string.Empty;
    public long NextVersion { get; set; } = 1;
    public string MemberRemoveChannel { get; set; } = string.Empty;
    public WelcomeSettingSnapshot? AppliedConfig { get; set; }
    public WelcomeAttemptRecord? LatestAttempt { get; set; }
}

public sealed class ApplyFailureEntry
{
    public DateTimeOffset TimestampUtc { get; set; }
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public long? Version { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public sealed class PortalPersistentState
{
    public DateTimeOffset? LastHeartbeatUtc { get; set; }
    public bool? BotIsConnected { get; set; }
    public string? BotTag { get; set; }
    public Dictionary<string, BotGuildSnapshot> Guilds { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, GuildWelcomeState> WelcomeStates { get; set; } = new(StringComparer.Ordinal);
    public List<ApplyFailureEntry> RecentFailures { get; set; } = [];
}

// --- API Request / Response DTOs ---

public sealed class BotSyncRequest
{
    public bool IsConnected { get; set; }
    public string? BotTag { get; set; }
    public List<BotGuildSnapshot> Guilds { get; set; } = [];
}

public sealed class PendingWelcomeDirective
{
    public string GuildId { get; set; } = string.Empty;
    public long Version { get; set; }
    public bool Enabled { get; set; }
    public string ChannelId { get; set; } = string.Empty;
    public string WelcomeMessage { get; set; } = string.Empty;
}

public sealed class AuthoritativeAppliedWelcomeDto
{
    public string GuildId { get; set; } = string.Empty;
    public long Version { get; set; }
    public bool Enabled { get; set; }
    public string ChannelId { get; set; } = string.Empty;
    public string RemoveChannelId { get; set; } = string.Empty;
    public string WelcomeMessage { get; set; } = string.Empty;
}

public sealed class BotSyncResponse
{
    public DateTimeOffset ServerTimeUtc { get; set; }
    public List<PendingWelcomeDirective> PendingDirectives { get; set; } = [];
    public List<AuthoritativeAppliedWelcomeDto> AuthoritativeApplied { get; set; } = [];
}

public sealed class BotAckRequest
{
    public string GuildId { get; set; } = string.Empty;
    public long Version { get; set; }
    public bool Success { get; set; }
    public string? Reason { get; set; }
}

public sealed class SaveWelcomeSettingRequest
{
    public bool Enabled { get; set; }
    public string ChannelId { get; set; } = string.Empty;
    public string WelcomeMessage { get; set; } = string.Empty;
}

public sealed class ManageableGuildDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RoleLabel { get; set; } = string.Empty;
}

public sealed class OwnerDashboardDto
{
    public string ConnectionStatus { get; set; } = "未知";
    public string LastHeartbeatDisplay { get; set; } = "尚未回報";
    public DateTimeOffset? LastHeartbeatUtc { get; set; }
    public string? BotTag { get; set; }
    public bool ReadOnly { get; set; } = true;
    public bool DataSourceAvailable { get; set; } = true;
    public string GuildCountDisplay { get; set; } = "未知";
    public List<OwnerGuildItemDto> JoinedGuilds { get; set; } = [];
    public List<OwnerFailureItemDto> RecentFailures { get; set; } = [];
}

public sealed class OwnerGuildItemDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int MemberCount { get; set; }
}

public sealed class OwnerFailureItemDto
{
    public DateTimeOffset TimestampUtc { get; set; }
    public string TimestampDisplay { get; set; } = string.Empty;
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public long? Version { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public sealed class GuildWelcomeViewDto
{
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public List<GuildChannelOptionDto> SendableChannels { get; set; } = [];
    public WelcomeConfigDto? AppliedConfig { get; set; }
    public WelcomeAttemptDto? LatestAttempt { get; set; }
    public string CurrentStatusText { get; set; } = "尚未設定";
}

public sealed class GuildChannelOptionDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class WelcomeConfigDto
{
    public long Version { get; set; }
    public bool Enabled { get; set; }
    public string ChannelId { get; set; } = string.Empty;
    public string ChannelName { get; set; } = string.Empty;
    public string WelcomeMessage { get; set; } = string.Empty;
    public string UpdatedAtDisplay { get; set; } = string.Empty;
}

public sealed class WelcomeAttemptDto
{
    public long Version { get; set; }
    public bool Enabled { get; set; }
    public string ChannelId { get; set; } = string.Empty;
    public string WelcomeMessage { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string? FailureReason { get; set; }
    public string UpdatedAtDisplay { get; set; } = string.Empty;
}
