# Obfy.Diagnostics

Zero-dependency, MIT-licensed production crash-telemetry and stack-trace de-obfuscation bridges for **Obfy** symbol maps.

## Supported Telemetry Platforms

- **Sentry** (`ObfySentryBridge`) — de-obfuscates `Exception` stack traces and rewrites Sentry JSON event frames (`exception.values[*].stacktrace.frames[*]`).
- **Azure Application Insights** (`ObfyAppInsightsBridge`) — enriches exception telemetry properties with decoded types, methods, and frames.
- **Datadog** (`ObfyDatadogBridge`) — populates standard `error.type` / `error.stack` attributes with de-obfuscated frames.
- **OpenTelemetry** (`ObfyOpenTelemetryBridge`) — emits OTel semantic convention tags (`exception.type`, `exception.message`, `exception.stacktrace`, `obfy.deobfuscated`).
- **Encrypted Symbol Map Vault** (`ObfySymbolMapVault`) — encrypts `.obfymap` files with AES-256-GCM + PBKDF2-SHA256 (`OBFYMAP1`) for safe storage in CI artifacts, Azure Blob, S3, or Sentry.

## Quick Start

```csharp
using Obfy.Diagnostics;

var map = ObfySymbolMapVault.LoadFile("MyApp.obfymap");
var deobfuscator = new ObfyCrashDeobfuscator(map);

// OpenTelemetry
var otel = new ObfyOpenTelemetryBridge(deobfuscator);
otel.EnrichSpan(exception, (k, v) => activity?.SetTag(k, v));

// Sentry / App Insights / Datadog
var sentry = new ObfySentryBridge(deobfuscator);
var cleanTrace = sentry.DeobfuscateStackTrace(exception.ToString());
```
