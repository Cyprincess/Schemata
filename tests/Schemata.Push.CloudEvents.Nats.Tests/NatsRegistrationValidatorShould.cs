using System.Collections.Generic;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton.Models;
using Xunit;

namespace Schemata.Push.CloudEvents.Nats.Tests;

[Trait("Layer", "Unit")]
public sealed class NatsRegistrationValidatorShould
{
    [Fact]
    public void Reject_An_Empty_Publish_Subject_With_Valid_Connection_Metadata() {
        var validator = new NatsRegistrationValidator();
        var metadata = new Dictionary<string, string?> {
            [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Nats,
            [CloudEventsConstants.RegistrationConnection] = "broker",
        };

        var error = Assert.Throws<InvalidArgumentException>(() => validator.Validate("orders", new PushBindingMaterial(""), metadata));

        var detail = Assert.IsType<ErrorInfoDetail>(Assert.Single(error.Details!));
        Assert.Equal("registration.binding.address", detail.Metadata!["field"]);
    }

    [Theory]
    [InlineData("nats://name:secret@broker.example.test")]
    [InlineData("name:secret@broker")]
    [InlineData("broker east")]
    public void Reject_Connection_Strings_In_Enrollment_Metadata(string alias) {
        var validator = new NatsRegistrationValidator();
        var binding = new PushBindingMaterial("orders.paid");
        var metadata = new Dictionary<string, string?> {
            [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Nats,
            [CloudEventsConstants.RegistrationConnection] = alias,
        };

        var error = Assert.Throws<InvalidArgumentException>(() => validator.Validate("orders", binding, metadata));
        var details = Assert.IsType<ErrorInfoDetail>(Assert.Single(error.Details!));
        var field = Assert.Single(details.Metadata!);
        Assert.Equal("field", field.Key);
        Assert.Equal("metadata", field.Value);
    }
}
