# Changelog

All notable changes to the AIVory Monitor .NET Agent will be documented in this file.

This project adheres to [Semantic Versioning](https://semver.org/).

## [0.2.0] - 2026-12-23

### Added
- `Flush(timeout)` (default 3 s) on the agent and the connection
- Secrets (by name and by text pattern) are replaced with `[hidden]` before the send

### Changed
- No limit on reconnect attempts; exponential backoff up to 60 s. `MaxReconnectAttempts` is not used anymore
- Exceptions that the program catches itself are reported only with `CaptureHandledExceptions` / `AIVORY_CAPTURE_HANDLED=true`
- Default variable depth is 3, at most 1000 values per event; auto-properties are read through their fields

### Fixed
- A console program did not start without the ASP.NET Core runtime
- The API key had the wrong name in the register message, so the backend refused each valid key
- `System.Text.Json` 8.0.0 has two known security faults; 8.0.5 does not
- The exception payload had PascalCase keys, which the backend does not read
- Each error was reported only once, so an error that came back stayed unknown
- `UseAIVoryMonitor()` did not compile in an ASP.NET Core program, and `AddAIVoryMonitor()` did not start the agent
- The sampling rate now applies to manual captures too
- `Stop()` and `Dispose()` send the waiting events first
- An unhandled exception is sent before the process ends
- Events stay in a queue (max 100) until they are sent after `registered`
- The reconnect delay overflowed after many attempts
- The agent no longer captures its own connection errors

## [0.1.1] - 2026-02-27

### Changed
- Updated WebSocket endpoint to `wss://api.aivory.net/monitor/agent`

## [0.1.0] - 2026-02-16

### Added
- Automatic exception capture via AppDomain and DiagnosticSource
- ASP.NET Core middleware for HTTP request context
- Manual exception capture with CaptureException and CaptureAndRethrow
- Extension method `exception.CaptureWithAIVory()`
- Singleton agent pattern with thread-safe initialization
- WebSocket transport to AIVory backend
- ProcessExit handler for graceful shutdown
- ILogger integration for structured logging
- .NET 6, 7, and 8 target framework support
- Environment variable and programmatic configuration
