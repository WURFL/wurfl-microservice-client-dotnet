# Changelog

All notable changes to the WURFL Microservice .NET client are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased] — 2.5.0

### Changed
- Thread-safety: `DestroyConnection` and the `GetAll*` reader methods now take the cache locks consistently.
- Calls on a destroyed client now throw `WmException` instead of `NullReferenceException` or returning `null`.

### Fixed
- _(Remaining WPC-350 fixes will be listed here as they land.)_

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
