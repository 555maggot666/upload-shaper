namespace Jellyfin.Plugin.UploadShaper.Api;

/// <param name="Enabled">"Enable plugin" switch of the saved configuration (also false as long as none was applied).</param>
/// <param name="Active">The plugin actually steps in: initialized, configuration valid and enabled.</param>
/// <param name="RuntimeError">Last runtime error (initialization, applying the configuration, reconciling) or null.</param>
/// <param name="Upload">Null as long as no valid configuration was ever applied.</param>
/// <param name="Downloads">Null when the plugin is not active.</param>
/// <param name="HighestLimitMbps">Highest configured stream limit, 0 = unknown.</param>
/// <param name="BandwidthSaver">Null as long as no configuration was applied.</param>
/// <param name="RemoteStreams">What "stop active streams" would stop; null = the sessions could not be read.</param>
/// <param name="ReleasePausedAfterMinutes">Value in effect (the last valid configuration), 0 = never (also as long as there was none).</param>
public sealed record StatusResponse(
    bool Enabled,
    bool Active,
    string? RuntimeError,
    IReadOnlyList<string> ConfigErrors,
    UploadDto? Upload,
    double HighestLimitMbps,
    IReadOnlyList<StreamDto> Streams,
    IReadOnlyList<WarningDto> Warnings,
    DownloadsDto? Downloads,
    BandwidthSaverDto? BandwidthSaver,
    IReadOnlyList<RemoteStreamDto>? RemoteStreams,
    int ReleasePausedAfterMinutes);

/// <param name="Enabled">The switch of the saver.</param>
/// <param name="StreamLimitMbps">Limit of each new stream while it is on; 0 = not a number in the configuration.</param>
/// <param name="DownloadPoolMbps">What all limited downloads share while it is on; 0 like <c>StreamLimitMbps</c>.</param>
public sealed record BandwidthSaverDto(bool Enabled, double StreamLimitMbps, double DownloadPoolMbps);

/// <summary>A playing session of a remote client.</summary>
/// <param name="SeriesName">Episodes only: series name, else null (then <c>ItemName</c> is the title).</param>
/// <param name="Key">"{UserId:N}|{DeviceId}" as in <see cref="StreamDto"/>; null without a device id.</param>
/// <param name="ItemId">Item id without dashes.</param>
/// <param name="RestartBlocked">Only in the status: name of <c>RestartBlock</c>, null = can be restarted.</param>
/// <param name="Reason">
/// Only in answers to actions. Restart: for "Skipped" a name of <c>RestartBlock</c>; for "NotConfirmed" "KeepsPlaying",
/// "NotReported", "Stopped", "SendFailed" or "Unknown". Stop, "NotConfirmed" only: "Restarting" for a session that was
/// switching over to a restarted playback, else "NoRemoteControl" for a player without media control that has a second
/// session, else left out.
/// </param>
public sealed record RemoteStreamDto(
    string UserName,
    string DeviceName,
    string? SeriesName,
    int? SeasonNumber,
    int? EpisodeNumber,
    string? ItemName,
    string? Key,
    string ItemId,
    string? RestartBlocked = null,
    string? Reason = null);

/// <param name="Total">Remote streams that were told to stop.</param>
/// <param name="Stopped">How many of them really stopped.</param>
/// <param name="NotConfirmed">The others.</param>
public sealed record StopStreamsResponse(int Total, int Stopped, IReadOnlyList<RemoteStreamDto> NotConfirmed);

/// <param name="Total">Remote streams that were told to restart.</param>
/// <param name="Restarted">How many of them confirmed it.</param>
/// <param name="NotConfirmed">The others.</param>
/// <param name="Skipped">Remote streams that cannot be restarted; they got no command.</param>
public sealed record RestartStreamsResponse(
    int Total,
    int Restarted,
    IReadOnlyList<RemoteStreamDto> NotConfirmed,
    IReadOnlyList<RemoteStreamDto> Skipped);

/// <summary>The stream an action is meant for.</summary>
/// <param name="Key">"{UserId:N}|{DeviceId}".</param>
/// <param name="ItemId">What it plays, so that an outdated page never acts on something else.</param>
public sealed record StreamActionRequest(string? Key, string? ItemId);

/// <param name="Reason">Name of <c>RestartBlock</c>.</param>
public sealed record RestartRefusedDto(string Reason);

/// <param name="StreamsMbps">Reserved by streams.</param>
/// <param name="OtherMbps">Measured upload that no stream accounts for.</param>
/// <param name="DownloadsMbps">Used by limited downloads, at most their budget unless the throttle is failing; 0 when downloads are not limited.</param>
/// <param name="UsedMbps">Sum of streams, other and downloads.</param>
/// <param name="AvailableMbps">The value the next allocation uses.</param>
public sealed record UploadDto(
    double CapacityMbps,
    double SafetyReserveMbps,
    double StreamsMbps,
    double OtherMbps,
    double DownloadsMbps,
    double UsedMbps,
    double AvailableMbps,
    MeasurementDto Measurement);

/// <summary>Direct downloads of remote clients.</summary>
/// <param name="ActiveCount">All open downloads, limited or not.</param>
/// <param name="RateMbps">Limited downloads only: average of the last 5 full seconds, 0 without an active one.</param>
/// <param name="BudgetMbps">What all limited downloads may use now; rises gradually towards the target. Null if not limited or not calculable.</param>
/// <param name="TargetMbps">What all limited downloads should get; null like <c>BudgetMbps</c>.</param>
/// <param name="MinMbps">Null, like <c>MaxMbps</c>, when the download limit is off.</param>
/// <param name="Failing">The budget cannot be calculated or an open download could not be limited.</param>
/// <param name="Items">One entry per open download, oldest first.</param>
/// <param name="Users">One entry per user with an open download.</param>
public sealed record DownloadsDto(
    int ActiveCount,
    double RateMbps,
    double? BudgetMbps,
    double? TargetMbps,
    double? MinMbps,
    double? MaxMbps,
    bool Failing,
    IReadOnlyList<DownloadDto> Items,
    IReadOnlyList<DownloadUserDto> Users);

/// <param name="Key">Unique per download.</param>
/// <param name="ItemId">Item id without dashes, all zero = unknown.</param>
/// <param name="SeriesName">Episodes only: series name, else null (then <c>ItemName</c> is the title).</param>
/// <param name="ImageItemId">As for <see cref="StreamDto"/>.</param>
/// <param name="ItemName">Null = the title could not be read.</param>
/// <param name="UserId">Without dashes, all zero = no user (API key).</param>
/// <param name="UserName">Empty without a user or if the user is unknown.</param>
/// <param name="RateMbps">Current speed of this download.</param>
/// <param name="BudgetMbps">Its share of the download budget; null if unlimited or not limited after a failure.</param>
/// <param name="ProgressPercent">0 to 100, null = unknown.</param>
public sealed record DownloadDto(
    string Key,
    string ItemId,
    string? SeriesName,
    int? SeasonNumber,
    int? EpisodeNumber,
    string? ImageItemId,
    string? ImageTag,
    string? ItemName,
    string UserId,
    string UserName,
    string DeviceName,
    string ClientName,
    double RateMbps,
    double? BudgetMbps,
    bool Unlimited,
    double? ProgressPercent,
    DateTimeOffset SinceUtc);

/// <summary>Sums over the downloads of one user.</summary>
public sealed record DownloadUserDto(string UserId, string UserName, int ActiveCount, double RateMbps, double? BudgetMbps, bool Unlimited);

/// <param name="State">Name of <c>MeasurementState</c>.</param>
/// <param name="AverageMbps">Only set when the state is "Valid".</param>
/// <param name="LatestMbps">Last received value, null = none yet.</param>
/// <param name="AgeSeconds">Age of the last value, never negative; null = none yet.</param>
public sealed record MeasurementDto(string State, double? AverageMbps, double? LatestMbps, int? AgeSeconds, int WindowSeconds);

/// <param name="Key">Unique per stream: "{UserId:N}|{DeviceId}".</param>
/// <param name="ItemId">Item id without dashes.</param>
/// <param name="SeriesName">Episodes only: series name, else null (then <c>ItemName</c> is the episode title).</param>
/// <param name="ImageItemId">The series id for episodes, else the item; null together with <c>ImageTag</c> = no image.</param>
/// <param name="SourceMbps">Bitrate of the source, null = unknown.</param>
/// <param name="ClientMaxMbps">The maximum the client asked for, null = none below what the stream would otherwise need.</param>
/// <param name="Reason">Name of <c>LimitReason</c>; "AlreadyRunning" = taken over without a limit.</param>
/// <param name="AvailableAtStartMbps">Free upload when the limit was granted; 0 for "AlreadyRunning".</param>
/// <param name="Playback">Null unless a matching session with a known play method is running.</param>
/// <param name="LimitMbps">Null = unknown, the stream was already running when the plugin noticed it.</param>
/// <param name="State">"Pending", "Active", "Releasing" or "Inactive" (paused so long that nothing is reserved).</param>
/// <param name="ReleasingInSeconds">Only for state "Releasing": seconds until the release, else null.</param>
/// <param name="SinceUtc">When the limit was granted; for "AlreadyRunning" when the stream was noticed.</param>
/// <param name="PausedForSeconds">Only for "Active" and "Inactive": length of the current pause, else null.</param>
/// <param name="Playing">A remote session with this key is playing the item, so it can be stopped.</param>
/// <param name="RestartBlocked">Only while <c>Playing</c>: name of <c>RestartBlock</c>, null = can be restarted.</param>
/// <param name="PositionSeconds">Playback position, estimated for the moment of the answer; null = unknown or another item plays.</param>
/// <param name="RuntimeSeconds">Runtime of the item; null = unknown or another item plays.</param>
/// <param name="Paused">Paused in the player; null = no matching session.</param>
public sealed record StreamDto(
    string Key,
    string ItemId,
    string? SeriesName,
    int? SeasonNumber,
    int? EpisodeNumber,
    string? ImageItemId,
    string? ImageTag,
    double? SourceMbps,
    double? ClientMaxMbps,
    string Reason,
    double AvailableAtStartMbps,
    PlaybackDto? Playback,
    string UserName,
    string DeviceName,
    string ClientName,
    string ItemName,
    double? LimitMbps,
    double ReservedMbps,
    string State,
    DateTimeOffset SinceUtc,
    int? ReleasingInSeconds,
    int? PausedForSeconds,
    bool Playing,
    string? RestartBlocked,
    long? PositionSeconds,
    long? RuntimeSeconds,
    bool? Paused);

/// <param name="Method">"DirectPlay", "DirectStream" or "Transcode".</param>
/// <param name="VideoDirect">Transcode only: the video is not re-encoded; else null.</param>
/// <param name="TargetMbps">Transcode only: target bitrate, null = unknown.</param>
public sealed record PlaybackDto(string Method, bool? VideoDirect, double? TargetMbps);

/// <summary><c>Kind</c> is "Global" or "User"; <c>Name</c> is null for "Global".</summary>
public sealed record WarningDto(string Kind, string? Name, double LimitMbps);
