using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Options;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;

namespace Schemata.Scheduling.Foundation.Runtime;

/// <summary>Thread-safe registry that maps scheduled job keys to concrete job types.</summary>
public sealed class DefaultScheduledJobRegistry : IScheduledJobRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Type> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, string> _byType = new();
    private readonly IReadOnlyList<IScheduledJobKeyResolver> _resolvers;

    public DefaultScheduledJobRegistry(
        IEnumerable<IScheduledJobKeyResolver>? resolvers = null,
        IOptions<SchemataSchedulingOptions>?   options   = null
    ) {
        _resolvers = resolvers is null ? Array.Empty<IScheduledJobKeyResolver>() : [..resolvers];
        if (options is not null) {
            RegisterAll(options.Value.Jobs.Select(job => job.JobType));
        }
    }

    public void Register(Type jobType, string key) {
        ArgumentNullException.ThrowIfNull(jobType);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (!IsConcreteJob(jobType)) {
            return;
        }

        lock (_gate) {
            Bind(jobType, key);
        }
    }

    public void Register<T>(string? key = null)
        where T : class, IScheduledJob {
        if (key is null) {
            RegisterDefault(typeof(T));
        } else {
            Register(typeof(T), key);
        }
    }

    public Type? Resolve(string key) {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate) {
            if (_byKey.TryGetValue(key, out var jobType)) return jobType;
        }

        foreach (var resolver in _resolvers) {
            if (resolver.ResolveType(key) is not { } resolved || !IsConcreteJob(resolved)) continue;

            lock (_gate) {
                if (_byKey.TryGetValue(key, out var registered)) return registered;
                if (_byType.ContainsKey(resolved)) continue;

                Bind(resolved, key);
                return resolved;
            }
        }

        return null;
    }

    public string? ResolveKey(Type jobType) {
        ArgumentNullException.ThrowIfNull(jobType);
        if (!IsConcreteJob(jobType)) return null;
        lock (_gate) {
            if (_byType.TryGetValue(jobType, out var key)) return key;
        }

        if (ResolveFromResolvers(jobType) is not { } resolved) return null;

        lock (_gate) {
            if (_byType.TryGetValue(jobType, out var registered)) return registered;

            ArgumentException.ThrowIfNullOrWhiteSpace(resolved, "key");
            Bind(jobType, resolved);
            return resolved;
        }
    }

    public void RegisterAll(IEnumerable<Type> jobTypes) {
        ArgumentNullException.ThrowIfNull(jobTypes);

        foreach (var jobType in jobTypes) {
            RegisterDefault(jobType);
        }
    }

    private void RegisterDefault(Type jobType) {
        if (!IsConcreteJob(jobType)) return;
        lock (_gate) {
            if (_byType.ContainsKey(jobType)) return;
        }

        var resolved = ResolveFromResolvers(jobType);
        var key = resolved ?? DeclaredKey(jobType);
        lock (_gate) {
            if (_byType.ContainsKey(jobType)) return;
            if (resolved is not null) ArgumentException.ThrowIfNullOrWhiteSpace(key);
            Bind(jobType, key);
        }
    }

    private void Bind(Type jobType, string key) {
        if (_byKey.TryGetValue(key, out var registered) && registered != jobType) {
            throw new InvalidOperationException($"Job type '{jobType}' and key '{key}' conflict with an existing registration.");
        }

        if (_byType.TryGetValue(jobType, out var previous) && previous != key) {
            _byKey.Remove(previous);
        }

        _byKey[key] = jobType;
        _byType[jobType] = key;
    }

    private static bool IsConcreteJob(Type type) =>
        type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters && typeof(IScheduledJob).IsAssignableFrom(type);

    private string? ResolveFromResolvers(Type jobType) {
        foreach (var resolver in _resolvers) {
            if (resolver.ResolveKey(jobType) is { } resolved) {
                return resolved;
            }
        }

        return null;
    }

    /// <summary>
    ///     Reads the key from <see cref="ScheduledJobAttribute" />, else derives one by dropping
    ///     assembly qualification and generic arity and appending generic arguments as dotted short
    ///     names. A closed generic's assembly-qualified CLR name runs past 200 characters and carries
    ///     <c>`</c>, <c>[[</c>, <c>,</c>, <c>=</c> and spaces, which both a <c>jobs/{job}</c> segment
    ///     and the persisted key column reject.
    /// </summary>
    private static string DeclaredKey(Type jobType) {
        if (jobType.GetCustomAttribute<ScheduledJobAttribute>() is { Key: var declared } && !string.IsNullOrWhiteSpace(declared)) {
            return declared;
        }

        var builder = new StringBuilder(StripArity(jobType.FullName ?? jobType.Name));
        AppendArguments(builder, jobType);
        return builder.ToString();

        static void AppendArguments(StringBuilder builder, Type type) {
            if (!type.IsGenericType) {
                return;
            }

            foreach (var argument in type.GetGenericArguments()) {
                builder.Append('.').Append(StripArity(argument.Name));
                AppendArguments(builder, argument);
            }
        }

        static string StripArity(string name) {
            var arity = name.IndexOf('`');
            return arity < 0 ? name : name[..arity];
        }
    }
}
