# Obfy.Licensing

Free, MIT-licensed, **100% offline** asymmetric software licensing SDK for .NET with **zero external NuGet dependencies**.

- **Asymmetric RSA-3072-SHA256 signing** (`OBFYLIC1.<payload>.<signature>`): private key stays on your machine/server; only the public key ships in your application.
- **Claims:** product name, customer/email, expiration date, `maxMajorVersion` (perpetual-with-updates licensing), feature flags (`Pro`, `Enterprise`, etc.), custom metadata, and optional cross-platform HWID binding.
- **CLI tooling:** `obfy license keygen`, `obfy license sign`, `obfy license verify`, `obfy license hwid`.
- **Deep Obfy hardening:** Pair with `licensing.enabled: true` in `obfy.json` and `[ObfyRequireLicense]` in `Obfy.Attributes` to inject Anti-Tamper-bound, obfuscated license gates directly into your protected binary with zero runtime dependency on `Obfy.Licensing.dll`.
