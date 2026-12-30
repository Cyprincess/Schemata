using System.Net;
using System.Net.Http;
using Schemata.Push.CloudEvents.Http.WebHooks;
using Xunit;

namespace Schemata.Push.CloudEvents.Tests;

public sealed class CloudEventsWebHooksShould
{
    private const string Origin = "sender.example.test";

    [Fact]
    [Trait("Layer", "Unit")]
    public void Do_Not_Grant_From_Status_Alone() {
        using (var ok = new HttpResponseMessage(HttpStatusCode.NoContent)) {
            Assert.Null(WebHookConsent.ReadPermission(ok, Origin));

            // Mismatched origin rejected.
            ok.Headers.TryAddWithoutValidation("WebHook-Allowed-Origin", "other.example.test");
            ok.Headers.TryAddWithoutValidation("WebHook-Allowed-Rate", "6");
            Assert.Null(WebHookConsent.ReadPermission(ok, Origin));
        }

        // Single consent header (missing rate or missing origin) rejected.
        using (var missingRate = new HttpResponseMessage(HttpStatusCode.OK)) {
            missingRate.Headers.TryAddWithoutValidation("WebHook-Allowed-Origin", Origin);
            Assert.Null(WebHookConsent.ReadPermission(missingRate, Origin));
        }

        // Duplicate headers and comma-joined headers rejected.
        using (var dupOrigin = new HttpResponseMessage(HttpStatusCode.OK)) {
            dupOrigin.Headers.TryAddWithoutValidation("WebHook-Allowed-Origin", Origin);
            dupOrigin.Headers.TryAddWithoutValidation("WebHook-Allowed-Origin", "*");
            dupOrigin.Headers.TryAddWithoutValidation("WebHook-Allowed-Rate", "6");
            Assert.Null(WebHookConsent.ReadPermission(dupOrigin, Origin));
        }

        using (var commaOrigin = new HttpResponseMessage(HttpStatusCode.OK)) {
            commaOrigin.Headers.TryAddWithoutValidation("WebHook-Allowed-Origin", $"{Origin}, *");
            commaOrigin.Headers.TryAddWithoutValidation("WebHook-Allowed-Rate", "6");
            Assert.Null(WebHookConsent.ReadPermission(commaOrigin, Origin));
        }

        // Rate 0 and -1 rejected; positive int and "*" accepted.
        foreach (var badRate in new[] { "0", "-1", "6, 12", "" }) {
            using var resp = new HttpResponseMessage(HttpStatusCode.OK);
            resp.Headers.TryAddWithoutValidation("WebHook-Allowed-Origin", Origin);
            resp.Headers.TryAddWithoutValidation("WebHook-Allowed-Rate", badRate);
            Assert.Null(WebHookConsent.ReadPermission(resp, Origin));
        }

        using (var validFinite = new HttpResponseMessage(HttpStatusCode.OK)) {
            validFinite.Headers.TryAddWithoutValidation("WebHook-Allowed-Origin", Origin);
            validFinite.Headers.TryAddWithoutValidation("WebHook-Allowed-Rate", "6");
            Assert.Equal(new WebHookAllowedRate(6), WebHookConsent.ReadPermission(validFinite, Origin));
        }

        using (var validWildcard = new HttpResponseMessage(HttpStatusCode.NoContent)) {
            validWildcard.Headers.TryAddWithoutValidation("WebHook-Allowed-Origin", "*");
            validWildcard.Headers.TryAddWithoutValidation("WebHook-Allowed-Rate", "*");
            Assert.Equal(new WebHookAllowedRate(null), WebHookConsent.ReadPermission(validWildcard, Origin));
        }
    }

}
