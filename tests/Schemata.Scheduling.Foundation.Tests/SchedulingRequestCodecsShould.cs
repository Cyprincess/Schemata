using System;
using System.Collections.Generic;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Tests;

public sealed class SchedulingRequestCodecsShould
{
    [Fact]
    public void Trigger_And_Schedule_Codecs_Preserve_Case_Sensitive_Variables_And_Hide_Internal_Fields() {
        var uid = Guid.NewGuid();
        var due = new DateTime(2030, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        var pairs = new KeyValuePair<string, string?>[] {
            new("key", "lower"),
            new("Key", "upper"),
            new("empty", null),
        };
        var trigger = new TriggerJobRequest<SchemataJobExecution>(
            "sample-key",
            new("jobs/sample", "orders/1", pairs, uid, due, "export", """{"a":1}"""));

        var triggerCodec = new TriggerJobRequestCodec<SchemataJobExecution>();
        var restoredTrigger = triggerCodec.DecodeRequest(triggerCodec.EncodeRequest(trigger), principal: null);
        Assert.Equal("sample-key", restoredTrigger.JobKey);
        Assert.Equal(uid, restoredTrigger.Input.ExecutionUid);
        Assert.Equal(due, restoredTrigger.Input.StartTime);
        Assert.Equal(DateTimeKind.Utc, restoredTrigger.Input.StartTime!.Value.Kind);
        Assert.Equal(pairs, restoredTrigger.Input.Variables);

        var job = new SchemataJob {
            Key            = "slot:1",
            JobKey         = "sample-key",
            State          = JobState.Active,
            NextRunTime    = due,
            Variables      = new() { ["key"] = "lower", ["Key"] = "upper" },
            MessageContext = new() { ["tenant"] = "secret" },
        };
        var expected = new ScheduleRevision(uid, Guid.Parse("e60cd50e-4bc9-4c76-854c-c02b48121b4f"));
        var schedule = new ScheduleJobRequest<SchemataJob>(job, pairs, ReplaceVariables: true, Expected: expected);
        var scheduleCodec = new ScheduleJobRequestCodec<SchemataJob>();
        var scheduleJson = scheduleCodec.EncodeRequest(schedule);
        Assert.DoesNotContain("message_context", scheduleJson.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", scheduleJson.GetRawText(), StringComparison.Ordinal);

        var restoredSchedule = scheduleCodec.DecodeRequest(scheduleJson, principal: null);
        Assert.Null(restoredSchedule.Job.MessageContext);
        Assert.True(restoredSchedule.ReplaceVariables);
        Assert.Equal(expected, restoredSchedule.Expected);
        Assert.Equal(pairs, restoredSchedule.Variables);
        Assert.Equal("lower", restoredSchedule.Job.Variables!["key"]);
        Assert.Equal("upper", restoredSchedule.Job.Variables["Key"]);

        var scheduleResponse = scheduleCodec.EncodeResponse(job);
        Assert.DoesNotContain("secret", scheduleResponse.GetRawText(), StringComparison.Ordinal);
        var savedJob = scheduleCodec.DecodeResponse(scheduleResponse);
        Assert.Null(savedJob.MessageContext);
        Assert.Equal(due, savedJob.NextRunTime);
        Assert.Equal("lower", savedJob.Variables!["key"]);
        Assert.Equal("upper", savedJob.Variables["Key"]);

        var legacySchedule = scheduleCodec.EncodeRequest(new(job, pairs, ReplaceVariables: true));
        Assert.False(legacySchedule.TryGetProperty("expected", out _));
        var restoredLegacySchedule = scheduleCodec.DecodeRequest(legacySchedule, principal: null);
        Assert.Null(restoredLegacySchedule.Expected);
        Assert.Equal("slot:1", restoredLegacySchedule.Job.Key);

        var unschedule = new UnscheduleJobRequest("jobs/sample", expected);
        var unscheduleCodec = new UnscheduleJobRequestCodec();
        Assert.Equal(expected, unscheduleCodec.DecodeRequest(unscheduleCodec.EncodeRequest(unschedule), principal: null).Expected);
        var legacyUnschedule = unscheduleCodec.EncodeRequest(new("jobs/sample"));
        Assert.False(legacyUnschedule.TryGetProperty("expected", out _));
        var restoredLegacyUnschedule = unscheduleCodec.DecodeRequest(legacyUnschedule, principal: null);
        Assert.Null(restoredLegacyUnschedule.Expected);
        Assert.Equal("jobs/sample", restoredLegacyUnschedule.JobCanonicalName);

        var execution = new SchemataJobExecution {
            Uid            = uid,
            JobKey         = "sample-key",
            MessageContext = new() { ["tenant"] = "internal" },
            OccurrenceTime = due,
            StartTime      = due,
        };
        var executionJson = triggerCodec.EncodeResponse(execution);
        Assert.DoesNotContain("message_context", executionJson.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("occurrence_time", executionJson.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var restoredExecution = triggerCodec.DecodeResponse(executionJson);
        Assert.Equal(uid, restoredExecution.Uid);
        Assert.Equal(due, restoredExecution.StartTime);
        Assert.Null(restoredExecution.MessageContext);
        Assert.Null(restoredExecution.OccurrenceTime);
    }
}
