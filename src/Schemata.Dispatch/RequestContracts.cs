using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Dispatch;

/// <summary>
///     Contributes fixed domain <see cref="RequestContract" /> triplets evaluated against the final
///     host service table after startup registration completes, without instantiating handlers.
/// </summary>
public interface IRequestContractContributor
{
    /// <summary>Returns the closed contracts backed by actually installed handlers.</summary>
    IEnumerable<RequestContract> GetContracts(IServiceProviderIsService installed);
}

/// <summary>The immutable allowlist of registered request contracts.</summary>
public sealed class RequestContracts
{
    private readonly FrozenDictionary<string, RequestContract> _byName;
    private readonly FrozenDictionary<Type, RequestContract> _byRequest;

    /// <summary>Validates a one-to-one mapping between request types and names before publishing the catalog.</summary>
    public RequestContracts(
        IEnumerable<RequestContract>              contracts,
        IEnumerable<IRequestContractContributor>? contributors = null,
        IServiceProviderIsService?                installed    = null
    ) {
        var byName = new Dictionary<string, RequestContract>(StringComparer.Ordinal);
        var byRequest = new Dictionary<Type, RequestContract>();

        var all = new List<RequestContract>(contracts);
        if (contributors is not null && installed is not null) {
            foreach (var contributor in contributors) {
                foreach (var contributed in contributor.GetContracts(installed)) {
                    all.Add(contributed);
                }
            }
        }

        foreach (var contract in all) {
            if (string.IsNullOrWhiteSpace(contract.Name)) {
                throw new InvalidOperationException($"The request contract for '{contract.Request}' has an empty name.");
            }

            if (byName.TryGetValue(contract.Name, out var named)
                && (named.Request != contract.Request || named.Response != contract.Response)) {
                throw new InvalidOperationException($"Request contract name '{contract.Name}' is registered with different request or response types.");
            }

            if (byRequest.TryGetValue(contract.Request, out var typed)
                && (typed.Name != contract.Name || typed.Response != contract.Response)) {
                throw new InvalidOperationException($"Request type '{contract.Request}' has conflicting request contract registrations.");
            }

            if (named is not null) continue;
            byName.Add(contract.Name, contract);
            byRequest.Add(contract.Request, contract);
        }

        _byName = byName.ToFrozenDictionary(StringComparer.Ordinal);
        _byRequest = byRequest.ToFrozenDictionary();
    }

    /// <summary>Enumerates each distinct registration once.</summary>
    public ImmutableArray<RequestContract> All => _byName.Values;

    /// <summary>Requires a registered request with the declared response type.</summary>
    public RequestContract Require(Type request, Type response) {
        if (!_byRequest.TryGetValue(request, out var contract)) {
            throw new InvalidOperationException($"No request contract registered for '{request}'. Call AddRequestContract<TRequest, TResponse>(name).");
        }

        if (contract.Response != response) {
            throw new InvalidOperationException($"Request contract '{contract.Name}' has response type '{contract.Response}', not '{response}'.");
        }

        return contract;
    }

    /// <summary>Requires a contract by its case-sensitive name.</summary>
    public RequestContract Require(string name) => TryGet(name, out var contract)
        ? contract
        : throw new InvalidOperationException($"No request contract registered under '{name}'.");

    /// <summary>Checks an incoming name against the allowlist before decoding its payload.</summary>
    public bool TryGet(string name, [NotNullWhen(true)] out RequestContract? contract) =>
        _byName.TryGetValue(name, out contract);
}
