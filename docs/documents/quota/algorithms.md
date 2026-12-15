# Quota algorithms

A quota policy selects a keyed `IQuotaAlgorithm` to decide capacity. An algorithm evaluates a charge or computes a settlement transition; the accounting runtime owns persistence.

## Where the code lives

- `src/Schemata.Quota.Skeleton/IQuotaAlgorithm.cs` and `QuotaPolicy.cs`: decision, transition, and policy contracts.
- `src/Schemata.Quota.Foundation/Algorithms/`: `FixedWindowQuotaAlgorithm.cs`, `SlidingWindowQuotaAlgorithm.cs`, `TokenBucketQuotaAlgorithm.cs`, and `ConcurrencyQuotaAlgorithm.cs`.
- `src/Schemata.Quota.Foundation/Extensions/ServiceCollectionExtensions.cs`: keyed defaults.

## Fixed window

Key: `fixed-window`. The account's first reservation anchors its periods. Evaluation advances the window by whole periods as needed and discards previous-period committed and reserved usage. Admission counts both against `Limit`. Commit moves reserved usage to committed usage within the originating live window; release and expiry remove it. A rejection reports the delay to the next boundary.

## Sliding window

Key: `sliding-window`. Each accepted charge has a segment that ends one period after admission. The algorithm drops expired segments, then counts live committed and reserved amounts against `Limit`. A rejection reports the time until enough segments expire, or one period if these expirations cannot cover the deficit. Commit converts reserved usage to committed usage in that segment; neither commit nor release affects another segment's allocation.

## Token bucket

Key: `token-bucket`. Initial capacity and the refill cap are `Burst`, not `Limit`. Each elapsed whole period adds `Limit` tokens, preserving the remainder of the elapsed time for the next evaluation. Reserve subtracts the weighted amount immediately. Commit performs no refund; release and expiry refund up to the cap. The retry estimate multiplies the refill periods needed for the deficit by the policy period. It can saturate at `TimeSpan.MaxValue` and does not imply that a charge larger than `Burst` can ever fit.

## Concurrency

Key: `concurrency`. Reserved usage counts in-flight leases against `Limit`. Each reservation using this algorithm must supply an expiration. Commit, release, and expiry all free the lease without adding period consumption. The algorithm's retry delay is zero on rejection because it has no lease expiry schedule in its evaluation context; zero is not a guarantee that the next call can reserve capacity.

## Extension points

Register an `IQuotaAlgorithm` under the key used by the policy. Preserve the meaning of a key used by outstanding reservations: settlement reloads the saved key and policy values. Use a new version for a changed policy so old and new charges do not share account state. Accounting does not reject changed policy values across different operations that reuse the same name and version.

## Caveats

The built-in algorithms require positive `Limit` and `Burst`; fixed window, sliding window, and token bucket also require a positive period. Admission at exactly the available capacity is allowed, with `Burst` governing token-bucket admission and `Limit` governing the other algorithms. Extreme values can overflow checked sums or time calculations. Retry delays are estimates and do not reserve future capacity.

## See also

- [Quota overview](overview.md)
- [Accounting lifecycle](accounting.md)
