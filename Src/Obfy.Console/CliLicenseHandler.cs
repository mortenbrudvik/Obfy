using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Obfy.Licensing;

namespace Obfy.Console;

/// <summary>
/// Implements the <c>obfy license</c> command group (<c>keygen</c>, <c>sign</c>, <c>verify</c>, <c>hwid</c>)
/// for 100% offline RSA-3072 software licensing.
/// </summary>
internal static class CliLicenseHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static Command CreateCommand()
    {
        var licenseCmd = new Command("license", "Generate RSA keypairs, sign, and verify offline .obfylic licenses");
        licenseCmd.Subcommands.Add(CreateKeygenCommand());
        licenseCmd.Subcommands.Add(CreateSignCommand());
        licenseCmd.Subcommands.Add(CreateVerifyCommand());
        licenseCmd.Subcommands.Add(CreateHwidCommand());
        return licenseCmd;
    }

    private static Command CreateKeygenCommand()
    {
        var outOption = new Option<DirectoryInfo>("--out", "-o")
        {
            Description = "Directory to write private.pem and public.pem",
            DefaultValueFactory = _ => new DirectoryInfo("keys")
        };
        var bitsOption = new Option<int>("--bits")
        {
            Description = "RSA key size in bits (2048, 3072, or 4096)",
            DefaultValueFactory = _ => 3072
        };
        var forceOption = new Option<bool>("--force", "-f")
        {
            Description = "Overwrite existing private.pem / public.pem files"
        };

        var cmd = new Command("keygen", "Generate a new offline RSA keypair (private.pem + public.pem)")
        {
            outOption,
            bitsOption,
            forceOption
        };

        cmd.SetAction(async (parseResult, cancellationToken) =>
        {
            var outDir = parseResult.GetValue(outOption) ?? new DirectoryInfo("keys");
            var bits = parseResult.GetValue(bitsOption);
            var force = parseResult.GetValue(forceOption);
            var stdout = parseResult.InvocationConfiguration.Output;
            var err = parseResult.InvocationConfiguration.Error;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var privatePath = Path.Combine(outDir.FullName, "private.pem");
                var publicPath = Path.Combine(outDir.FullName, "public.pem");

                if (!force && (File.Exists(privatePath) || File.Exists(publicPath)))
                {
                    CliConsoleRenderer.WriteCliError(err,
                        $"Key file(s) already exist in '{outDir.FullName}'. Pass --force to overwrite.");
                    return 1;
                }

                var (privatePem, publicPem) = ObfyLicenseSigner.GenerateKeyPair(bits);
                Directory.CreateDirectory(outDir.FullName);

                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                await File.WriteAllTextAsync(privatePath, privatePem, utf8NoBom, cancellationToken).ConfigureAwait(false);
                await File.WriteAllTextAsync(publicPath, publicPem, utf8NoBom, cancellationToken).ConfigureAwait(false);

                stdout.WriteLine($"Generated RSA-{bits} keypair:");
                stdout.WriteLine($"  Private (keep secret on build/license server): {privatePath}");
                stdout.WriteLine($"  Public  (embed via licensing.publicKeyFile):   {publicPath}");
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CliConsoleRenderer.WriteCliError(err, ex.Message);
                return 1;
            }
        });

        return cmd;
    }

    private static Command CreateSignCommand()
    {
        var keyOption = new Option<FileInfo?>("--key", "-k")
        {
            Description = "Path to PKCS#8 RSA private key PEM file (private.pem)",
            Required = true
        };
        var productOption = new Option<string?>("--product", "-p")
        {
            Description = "Product name bound to the license",
            Required = true
        };
        var customerOption = new Option<string?>("--customer")
        {
            Description = "Optional licensee name or organization"
        };
        var emailOption = new Option<string?>("--email")
        {
            Description = "Optional licensee email address"
        };
        var idOption = new Option<string?>("--id")
        {
            Description = "Optional explicit license ID (auto-generated when omitted)"
        };
        var expiresOption = new Option<string?>("--expires")
        {
            Description = "Optional UTC expiration date or ISO-8601 timestamp (e.g. 2027-12-31)"
        };
        var maxMajorOption = new Option<int?>("--max-major")
        {
            Description = "Optional maximum covered major version (e.g. 2)"
        };
        var featuresOption = new Option<string[]>("--features")
        {
            Description = "Optional feature flags (comma-separated or repeated, e.g. --features Pro,Export)",
            AllowMultipleArgumentsPerToken = true
        };
        var hwidOption = new Option<string?>("--hwid")
        {
            Description = "Optional machine hardware ID (from 'obfy license hwid')"
        };
        var metaOption = new Option<string[]>("--meta")
        {
            Description = "Optional key=value metadata entries",
            AllowMultipleArgumentsPerToken = true
        };
        var outputOption = new Option<FileInfo?>("--output", "-o")
        {
            Description = "Output .obfylic file path (writes to stdout when omitted)"
        };

        var cmd = new Command("sign", "Sign a new offline .obfylic license file with your private RSA key")
        {
            keyOption,
            productOption,
            customerOption,
            emailOption,
            idOption,
            expiresOption,
            maxMajorOption,
            featuresOption,
            hwidOption,
            metaOption,
            outputOption
        };

        cmd.SetAction(async (parseResult, cancellationToken) =>
        {
            var keyFile = parseResult.GetValue(keyOption);
            var product = parseResult.GetValue(productOption);
            var customer = parseResult.GetValue(customerOption);
            var email = parseResult.GetValue(emailOption);
            var id = parseResult.GetValue(idOption);
            var expiresRaw = parseResult.GetValue(expiresOption);
            var maxMajor = parseResult.GetValue(maxMajorOption);
            var rawFeatures = parseResult.GetValue(featuresOption) ?? [];
            var hwid = parseResult.GetValue(hwidOption);
            var rawMeta = parseResult.GetValue(metaOption) ?? [];
            var output = parseResult.GetValue(outputOption);
            var stdout = parseResult.InvocationConfiguration.Output;
            var err = parseResult.InvocationConfiguration.Error;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (keyFile is null || !keyFile.Exists)
                {
                    CliConsoleRenderer.WriteCliError(err, $"Private key file not found: {keyFile?.FullName ?? "(none)"}");
                    return 1;
                }

                DateTimeOffset? expiresUtc = null;
                if (!string.IsNullOrWhiteSpace(expiresRaw))
                {
                    var trimmed = expiresRaw.Trim();
                    if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    {
                        expiresUtc = new DateTimeOffset(d.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                    }
                    else if (DateTimeOffset.TryParse(
                        trimmed,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var dto))
                    {
                        expiresUtc = dto.ToUniversalTime();
                    }
                    else
                    {
                        CliConsoleRenderer.WriteCliError(err, $"Invalid --expires date/timestamp: '{expiresRaw}'.");
                        return 1;
                    }
                }

                var features = rawFeatures
                    .SelectMany(static f => f.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var meta = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in rawMeta)
                {
                    var eq = entry.IndexOf('=');
                    if (eq <= 0)
                    {
                        CliConsoleRenderer.WriteCliError(err, $"Invalid --meta entry '{entry}'. Expected key=value.");
                        return 1;
                    }
                    meta[entry[..eq].Trim()] = entry[(eq + 1)..].Trim();
                }

                var payload = new ObfyLicensePayload
                {
                    Id = id?.Trim() ?? string.Empty,
                    Product = product!.Trim(),
                    Customer = string.IsNullOrWhiteSpace(customer) ? null : customer.Trim(),
                    Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
                    IssuedUtc = DateTimeOffset.UtcNow,
                    ExpiresUtc = expiresUtc,
                    MaxMajorVersion = maxMajor,
                    Features = features,
                    HardwareId = string.IsNullOrWhiteSpace(hwid) ? null : hwid.Trim(),
                    Metadata = meta
                };

                var privatePem = await File.ReadAllTextAsync(keyFile.FullName, cancellationToken).ConfigureAwait(false);
                var token = ObfyLicenseSigner.Sign(payload, privatePem);

                if (output is not null)
                {
                    var dir = output.DirectoryName;
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    await File.WriteAllTextAsync(output.FullName, token + "\n", new UTF8Encoding(false), cancellationToken)
                        .ConfigureAwait(false);
                    stdout.WriteLine($"Signed license '{payload.Id}' written to {output.FullName}");
                }
                else
                {
                    stdout.WriteLine(token);
                }

                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CliConsoleRenderer.WriteCliError(err, ex.Message);
                return 1;
            }
        });

        return cmd;
    }

    private static Command CreateVerifyCommand()
    {
        var licenseArg = new Argument<FileInfo>("license")
        {
            Description = "Path to the signed .obfylic license file"
        };
        var publicKeyOption = new Option<FileInfo?>("--public-key", "-k")
        {
            Description = "Path to SPKI RSA public key PEM file (public.pem)",
            Required = true
        };
        var productOption = new Option<string?>("--product", "-p")
        {
            Description = "Optional expected product name"
        };
        var featureOption = new Option<string?>("--feature")
        {
            Description = "Optional required feature claim"
        };
        var majorOption = new Option<int?>("--major")
        {
            Description = "Optional running major version to check against maxMajorVersion"
        };
        var checkHwidOption = new Option<bool>("--check-hwid")
        {
            Description = "Require the license to carry a matching HWID for this machine"
        };
        var saltOption = new Option<string?>("--salt")
        {
            Description = "Optional salt used when computing the local machine HWID"
        };
        var formatOption = new Option<string>("--format", "-f")
        {
            Description = "Output format: text or json",
            DefaultValueFactory = _ => "text"
        };

        var cmd = new Command("verify", "Verify an offline .obfylic license file against a public key")
        {
            licenseArg,
            publicKeyOption,
            productOption,
            featureOption,
            majorOption,
            checkHwidOption,
            saltOption,
            formatOption
        };

        cmd.SetAction(async (parseResult, cancellationToken) =>
        {
            var licenseFile = parseResult.GetValue(licenseArg)!;
            var publicKeyFile = parseResult.GetValue(publicKeyOption);
            var product = parseResult.GetValue(productOption);
            var feature = parseResult.GetValue(featureOption);
            var major = parseResult.GetValue(majorOption);
            var checkHwid = parseResult.GetValue(checkHwidOption);
            var salt = parseResult.GetValue(saltOption);
            var format = (parseResult.GetValue(formatOption) ?? "text").Trim().ToLowerInvariant();
            var stdout = parseResult.InvocationConfiguration.Output;
            var err = parseResult.InvocationConfiguration.Error;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (publicKeyFile is null || !publicKeyFile.Exists)
                {
                    CliConsoleRenderer.WriteCliError(err, $"Public key file not found: {publicKeyFile?.FullName ?? "(none)"}");
                    return 1;
                }

                var publicPem = await File.ReadAllTextAsync(publicKeyFile.FullName, cancellationToken).ConfigureAwait(false);
                var result = ObfyLicenseValidator.ValidateFile(
                    licenseFile.FullName,
                    publicPem,
                    new ObfyLicenseValidationOptions
                    {
                        ExpectedProduct = product,
                        RequiredFeature = feature,
                        CurrentMajorVersion = major,
                        RequireHardwareMatch = checkHwid,
                        HardwareSalt = salt
                    });

                if (format == "json")
                {
                    stdout.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
                }
                else
                {
                    stdout.WriteLine(result.IsValid ? "Status: VALID" : $"Status: INVALID ({result.FailureReason})");
                    stdout.WriteLine($"Message: {result.Message}");
                    if (result.Payload is { } p)
                    {
                        stdout.WriteLine($"  ID:       {p.Id}");
                        stdout.WriteLine($"  Product:  {p.Product}");
                        if (!string.IsNullOrEmpty(p.Customer)) stdout.WriteLine($"  Customer: {p.Customer}");
                        if (p.ExpiresUtc.HasValue) stdout.WriteLine($"  Expires:  {p.ExpiresUtc.Value:O}");
                        if (p.MaxMajorVersion.HasValue) stdout.WriteLine($"  MaxMajor: {p.MaxMajorVersion.Value}");
                        if (p.Features.Count > 0) stdout.WriteLine($"  Features: {string.Join(", ", p.Features)}");
                        if (!string.IsNullOrEmpty(p.HardwareId)) stdout.WriteLine($"  HWID:     {p.HardwareId}");
                    }
                }

                return result.IsValid ? 0 : 1;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CliConsoleRenderer.WriteCliError(err, ex.Message);
                return 1;
            }
        });

        return cmd;
    }

    private static Command CreateHwidCommand()
    {
        var saltOption = new Option<string?>("--salt")
        {
            Description = "Optional product salt mixed into the SHA-256 hardware fingerprint"
        };

        var cmd = new Command("hwid", "Print this machine's salted SHA-256 hardware ID for HWID-locked licenses")
        {
            saltOption
        };

        cmd.SetAction((parseResult, _) =>
        {
            var salt = parseResult.GetValue(saltOption);
            parseResult.InvocationConfiguration.Output.WriteLine(ObfyHardwareId.Compute(salt));
            return Task.FromResult(0);
        });

        return cmd;
    }
}
