using System;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Skeleton.Tests;

public class OperationEnvelopeShould
{
    [Fact]
    public void MapSucceededExecution_ToDoneOperationWithResponse() {
        var execution = new SchemataJobExecution {
            Name          = "abc",
            CanonicalName = "operations/abc",
            Job           = "jobs/report",
            Subject       = "reports/daily",
            Method        = "run",
            State         = ExecutionState.Succeeded,
            StartTime     = DateTime.UnixEpoch,
            EndTime       = DateTime.UnixEpoch.AddSeconds(5),
            Output        = "{\"ok\":true}",
        };

        var operation = OperationMapper.FromExecution(execution);

        Assert.Equal("abc", operation.Name);
        Assert.Equal("operations/abc", operation.CanonicalName);
        Assert.True(operation.Done);
        Assert.Null(operation.Error);
        Assert.Equal("{\"ok\":true}", operation.Response?.Output);
        Assert.Equal("run", operation.Metadata?.Method);
        Assert.Equal("jobs/report", operation.Metadata?.Job);
        Assert.Equal("reports/daily", operation.Metadata?.Subject);
        Assert.Equal(execution.StartTime, operation.Metadata?.StartTime);
        Assert.Equal(execution.EndTime, operation.Metadata?.EndTime);
    }

    [Fact]
    public void MapPendingExecution_ToUndoneOperationWithoutResult() {
        var execution = new SchemataJobExecution {
            Name          = "ghi",
            CanonicalName = "operations/ghi",
            Job           = "jobs/report",
            State         = ExecutionState.Pending,
            StartTime     = DateTime.UnixEpoch,
        };

        var operation = OperationMapper.FromExecution(execution);

        Assert.False(operation.Done);
        Assert.Null(operation.Error);
        Assert.Null(operation.Response);
    }

    [Fact]
    public void FromExecution_WhenStateIsFailedWithRecentError_PopulatesDoneTrueAndErrorCodeTwoAndMessage() {
        var execution = new SchemataJobExecution {
            Name          = "def",
            CanonicalName = "operations/def",
            Job           = "jobs/report",
            State         = ExecutionState.Failed,
            StartTime     = DateTime.UnixEpoch,
            EndTime       = DateTime.UnixEpoch.AddSeconds(5),
            RecentError   = "Boom",
        };

        var operation = OperationMapper.FromExecution(execution);

        Assert.True(operation.Done);
        Assert.Null(operation.Response);
        Assert.NotNull(operation.Error);
        Assert.Equal(2, operation.Error!.Code);
        Assert.Equal("Boom", operation.Error.Message);
    }

    [Fact]
    public void DoesNotInventAnOperationName_FromItsStorageIdentifier() {
        var operation = OperationMapper.FromExecution(new() { Uid = Guid.NewGuid() });
        Assert.Null(operation.Name);
        Assert.Null(operation.CanonicalName);
    }

    [Theory]
    [InlineData("reports/daily")]
    [InlineData("tenants/acme/reports/daily")]
    public void Missing_Subject_Is_Not_Inferred_From_Execution_Payload(string value) {
        var execution = new SchemataJobExecution {
            Job = "jobs/report", ArgsJson = value, Output = value,
            Variables = new() { ["subject"] = value, ["tenant"] = value },
            MessageContext = new() { ["subject"] = value, ["tenant"] = value },
        };
        var operation = OperationMapper.FromExecution(execution);
        Assert.Null(operation.Metadata?.Subject);
        Assert.Equal("jobs/report", operation.Metadata?.Job);
    }

}
