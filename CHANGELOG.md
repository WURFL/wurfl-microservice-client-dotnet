# Changelog

All notable changes to the WURFL Microservice .NET client are documented in this file.

This project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [2.6.0]

### Added
- `GetCacheStats` / `ResetCacheStats` and `JSONStatsData` to read cache hit/miss statistics for the user-agent and device-id caches. Counters are tracked only while caching is enabled, and are reset on an explicit `ResetCacheStats` call or whenever the caches are cleared.

### Fixed
- Cache invalidation now clears the caches only when the server reports a strictly newer WURFL load time (`ltime`). An out-of-order or older `ltime` no longer clears the caches or moves the stored load time backwards, and the check-then-replace of the stored `ltime` is now thread-safe.
- Reload safety: a device fetched against a previous WURFL load is no longer stored into a cache that a newer load cleared while the request was in flight.

## [2.5.0]

### Changed
- Breaking: net8.0 now builds against the ASP.NET Core shared framework (`FrameworkReference Microsoft.AspNetCore.App`) instead of the `Microsoft.AspNetCore.Http` 2.1.x package, aligning it with net9.0+. Consumers targeting net8.0 now require the ASP.NET Core shared runtime to be installed (as net9.0+ already did). net6.0 and net7.0 (both end-of-life) stay on the `Microsoft.AspNetCore.Http` 2.1.x package.
- Breaking: calls on a destroyed client now throw `WmException` instead of `NullReferenceException`/`null`.
- `LookupRequest` with a null request-header collection now throws `WmException` instead of `NullReferenceException`.

### Removed
- Breaking: support for .NET Framework 4.5.2. The minimum supported .NET Framework is now 4.6.2.

### Fixed
- Thread-safety in cache access and connection teardown.

## [2.4.0]

### Added
- Support for .NET 11.
- `SetCacheType` / `GetCacheType` to select the UA/headers cache key type (`Plain` or `MD5Hashed`).

### Fixed
- Faster server lookups.

## [2.3.0]

### Added
- Support for .NET 9 and .NET 10.

### Fixed
- `GetAllVersionsForOS` is now thread-safe.
- The client version string reported by `GetApiVersion` now matches the package version.

## [2.2.0]

### Added
- Support for .NET 6, 7, 8 and .NET Framework 4.6.2, 4.7.2, 4.8.1.

### Changed
- Package refactoring.

## [2.1.4]

### Security
- Updated dependencies to fix a vulnerability.

## [2.1.3]

### Added
- Support for .NET 5.

## [2.1.2]

### Fixed
- "Could not load file or assembly 'System.Net.Http.Formatting'" error: set the target framework to netcoreapp3.1.

## [2.1.1]

### Added
- Cache usage tests.
- Use of HTTP headers in sample app detection.

## [2.1.0]

### Added
- `LookupHeaders` method on the client.

### Changed
- Improved tests.

## [2.0.4]

### Fixed
- Naming issue in the .NET Core package.

## [2.0.3]

### Added
- Support for .NET Core framework 2.2.0 (not included in this package).

## [2.0.2]

### Changed
- Better packaging and information for the NuGet release.

## [2.0.1]

- Initial release.
