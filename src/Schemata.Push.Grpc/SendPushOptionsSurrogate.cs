using System;
using ProtoBuf;
using ProtoBuf.WellKnownTypes;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Grpc;

[ProtoContract(Name = nameof(SendPushOptions))]
public sealed class SendPushOptionsSurrogate
{
    [ProtoMember(1)]
    public PushPriority? Priority { get; set; }

    [ProtoMember(2)]
    public Duration? TimeToLive { get; set; }

    [ProtoMember(3)]
    public string? CollapseKey { get; set; }

    [ProtoMember(4)]
    public string? DedupId { get; set; }

    public static SendPushOptionsSurrogate? FromOptions(SendPushOptions? options) {
        if (options is null) {
            return null;
        }

        Duration? raw = options.RawDuration ?? (options.TimeToLive is { } duration
            ? new Duration(duration.Ticks / TimeSpan.TicksPerSecond,
                           (int)(duration.Ticks % TimeSpan.TicksPerSecond * 100))
            : null);

        return new() {
            Priority    = options.Priority,
            TimeToLive  = raw,
            CollapseKey = options.CollapseKey,
            DedupId     = options.DedupId,
        };
    }

    public static SendPushOptions? ToOptions(SendPushOptionsSurrogate? surrogate) {
        if (surrogate is null) {
            return null;
        }

        var options = new SendPushOptions {
            Priority    = surrogate.Priority,
            CollapseKey = surrogate.CollapseKey,
            DedupId     = surrogate.DedupId,
            RawDuration = surrogate.TimeToLive,
        };

        if (surrogate.TimeToLive is { } raw) {
            var seconds = raw.Seconds;
            var nanos   = raw.Nanoseconds;
            options.InvalidDuration = nanos is < -999999999 or > 999999999 || nanos % 100 != 0
                                   || (seconds > 0 && nanos < 0) || (seconds < 0 && nanos > 0);
            options.TimeToLive = null;
            if (!options.InvalidDuration) {
                try {
                    options.TimeToLive = TimeSpan.FromTicks(checked(seconds * TimeSpan.TicksPerSecond + nanos / 100));
                } catch (OverflowException) {
                    options.InvalidDuration = true;
                }
            }
        }

        return options;
    }
}
