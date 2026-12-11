# Retired CI workflows

The development release workflow now builds the WebUI once, runs native migration, parser, scheduling and publication regression suites on Windows and Linux x64, and qualifies the same packaged payloads and Docker images used for publishing. The parser's full suite already includes AuditRegression and ScanReuseRegression. Windows installer testing, ARM64 packages, Docker offline image testing and Mihon extension workflows remain active.

The former foundation, migrations, T02 audit and one-time branch-specific qualification workflows are preserved here for historical reference rather than running as GitHub Actions. Their scripts and fixtures remain in the repository. Reintroduce a historical qualification as an explicitly scoped workflow when needed; do not treat a retired one-time branch gate as a current required check.

PR runs are canceled when superseded. Main builds still publish the exact merged revision; they do not reuse a differently versioned PR artifact. Check branch rules for retired required check names before merging.
