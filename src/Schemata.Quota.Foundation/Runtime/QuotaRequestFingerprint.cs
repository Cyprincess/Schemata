using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Schemata.Quota.Skeleton;

namespace Schemata.Quota.Foundation.Runtime;

internal static class QuotaRequestFingerprint
{
    internal static string Compute(QuotaScope scope, QuotaSubject subject, IEnumerable<QuotaCharge> charges, DateTimeOffset? expiresAt) {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true)) {
            writer.Write(scope.Value);
            writer.Write(subject.Value);
            foreach (var charge in charges) {
                WritePolicy(writer, charge.Policy);
                writer.Write(charge.Metric.Value);
                writer.Write(charge.Amount);
            }

            writer.Write(expiresAt.HasValue);
            if (expiresAt is { } expiry) writer.Write(expiry.UtcTicks);
        }

        return Hash(stream);
    }

    internal static string ComputePolicy(QuotaPolicy policy) {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true)) {
            WritePolicy(writer, policy);
        }

        return Hash(stream);
    }

    private static void WritePolicy(BinaryWriter writer, QuotaPolicy policy) {
        writer.Write(policy.Name);
        writer.Write(policy.Version);
        writer.Write(policy.Algorithm);
        writer.Write(policy.Limit);
        writer.Write(policy.Period.Ticks);
        writer.Write(policy.Burst);
    }

    private static string Hash(MemoryStream stream) =>
        Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
}
