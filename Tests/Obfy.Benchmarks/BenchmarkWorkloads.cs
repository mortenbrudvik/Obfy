namespace Obfy.Benchmarks;

/// <summary>
/// Five realistic, multi-domain C# workloads compiled via Roslyn in Release mode to benchmark
/// decompiler resistance, runtime overhead, binary size delta, and 100% functional correctness.
/// </summary>
public static class BenchmarkWorkloads
{
    public static IReadOnlyList<BenchmarkWorkload> All { get; } =
    [
        new BenchmarkWorkload(
            Id: "crypto-pricing",
            Name: "Crypto & Pricing Engine",
            Category: "Business Logic & IP",
            Description: "Internal pricing formulas, ARX bit-mixing checksums, secret API keys, and magic constants.",
            SourceCode: """
                using System;
                using Obfy.Attributes;

                namespace Bench.CryptoPricing;

                internal sealed class PricingSecretVault
                {
                    private const string SigningApiKey = "sk_live_obfy_98421_secret_vault";
                    private const string TelemetryEndpoint = "https://vault.internal.example/v2/audit";
                    private const string InternalSalt = "OBFY_BENCH_PEPPER_2026_ALPHA";
                    private const string EnterpriseTierTag = "ENTERPRISE_PLATINUM_UNLOCK";

                    internal int SecretSeedFactor = 997313;

                    [ObfyVirtualize]
                    internal int ComputeTierScore(int baseAmount, int regionCode, bool isPartner)
                    {
                        unchecked
                        {
                            int acc = baseAmount * 314159265;
                            acc ^= regionCode * 0x5F3759DF;
                            acc += SecretSeedFactor;
                            if (isPartner)
                            {
                                acc = (acc ^ 0x27D4EB2D) + 7319;
                            }
                            else
                            {
                                acc = (acc + 0x1B873593) ^ 48271;
                            }

                            for (int i = 0; i < 6; i++)
                            {
                                acc = ((acc << 5) | (int)((uint)acc >> 27)) ^ (i * 0x45D9F3B);
                                acc += (acc & 0xFF) * 17;
                            }

                            return acc & 0x7FFFFFFF;
                        }
                    }

                    internal string BuildSignedBanner(int score)
                    {
                        return $"{EnterpriseTierTag}|{SigningApiKey.Length}|{TelemetryEndpoint.Length}|{InternalSalt.Length}|{score}";
                    }
                }

                internal static class ChecksumMixer
                {
                    [ObfyVirtualize]
                    internal static long MixSeries(int count, int seed)
                    {
                        unchecked
                        {
                            long total = 0;
                            int state = seed ^ 0x5F3759DF;
                            for (int i = 0; i < count; i++)
                            {
                                state = (state * 1664525) + 1013904223;
                                state ^= (state >> 13);
                                state *= 0x27D4EB2D;
                                total += (state & 0xFFFF);
                            }
                            return total;
                        }
                    }
                }

                [ObfyKeep]
                public static class BenchmarkEntry
                {
                    [ObfyKeep]
                    public static string Run()
                    {
                        var vault = new PricingSecretVault();
                        var s1 = vault.ComputeTierScore(420, 7, true);
                        var s2 = vault.ComputeTierScore(1337, 3, false);
                        var banner = vault.BuildSignedBanner(s1 ^ s2);
                        var mix = ChecksumMixer.MixSeries(128, 997313);
                        return $"{banner}|{mix}";
                    }

                    [ObfyKeep]
                    public static long HotLoop(int iterations)
                    {
                        var vault = new PricingSecretVault();
                        long acc = 0;
                        for (int i = 0; i < iterations; i++)
                        {
                            acc += vault.ComputeTierScore(i, i & 7, (i & 1) == 0);
                        }
                        return acc;
                    }
                }
                """,
            TrackedIdentifiers:
            [
                "PricingSecretVault", "ComputeTierScore", "BuildSignedBanner",
                "SecretSeedFactor", "ChecksumMixer", "MixSeries"
            ],
            TrackedSecrets:
            [
                "sk_live_obfy_98421_secret_vault",
                "https://vault.internal.example/v2/audit",
                "OBFY_BENCH_PEPPER_2026_ALPHA",
                "ENTERPRISE_PLATINUM_UNLOCK"
            ],
            TrackedConstants: [997313, 314159265, 0x5F3759DF, 0x27D4EB2D]),

        new BenchmarkWorkload(
            Id: "async-linq-generics",
            Name: "Async, LINQ & Generics",
            Category: "Modern C# Patterns",
            Description: "Async Task state machines, generic repositories, LINQ pipelines, closures, and iterators.",
            SourceCode: """
                using System;
                using System.Collections.Generic;
                using System.Linq;
                using System.Threading.Tasks;
                using Obfy.Attributes;

                namespace Bench.AsyncLinq;

                internal sealed class GenericScoreCache<TKey, TVal> where TKey : notnull
                {
                    private readonly Dictionary<TKey, TVal> _backingMap = new();

                    internal void StoreEntry(TKey key, TVal value) => _backingMap[key] = value;

                    internal bool TryFetch(TKey key, out TVal value) => _backingMap.TryGetValue(key, out value!);

                    internal IEnumerable<TVal> EnumerateValues()
                    {
                        foreach (var kv in _backingMap)
                            yield return kv.Value;
                    }
                }

                internal sealed class AsyncPipelineRunner
                {
                    private const string PipelineSecretTag = "ASYNC_PIPELINE_TOKEN_7741";
                    private const string ReducerNamespace = "OBFY_STREAM_REDUCER_INTERNAL";

                    internal async Task<long> ExecutePipelineAsync(int seed)
                    {
                        await Task.Yield();
                        var cache = new GenericScoreCache<string, int>();
                        for (int i = 1; i <= 16; i++)
                        {
                            cache.StoreEntry($"{PipelineSecretTag}_{i}", ComputeWeighted(i, seed));
                        }

                        var filtered = cache.EnumerateValues()
                            .Where(v => (v & 1) == 0 || v > 500)
                            .Select((v, idx) => (long)v * (idx + 3))
                            .Aggregate(0L, (a, b) => unchecked(a + b));

                        return unchecked(filtered + ReducerNamespace.Length);
                    }

                    [ObfyVirtualize]
                    internal static int ComputeWeighted(int index, int seed)
                    {
                        unchecked
                        {
                            return ((index * 7919) ^ (seed + 104729)) & 0xFFFF;
                        }
                    }
                }

                [ObfyKeep]
                public static class BenchmarkEntry
                {
                    [ObfyKeep]
                    public static string Run()
                    {
                        var runner = new AsyncPipelineRunner();
                        var sum = runner.ExecutePipelineAsync(424242).GetAwaiter().GetResult();
                        return $"async:{sum}";
                    }

                    [ObfyKeep]
                    public static long HotLoop(int iterations)
                    {
                        long acc = 0;
                        for (int i = 0; i < iterations; i++)
                            acc += AsyncPipelineRunner.ComputeWeighted(i, 424242);
                        return acc;
                    }
                }
                """,
            TrackedIdentifiers:
            [
                "GenericScoreCache", "StoreEntry", "TryFetch", "EnumerateValues",
                "AsyncPipelineRunner", "ExecutePipelineAsync", "ComputeWeighted"
            ],
            TrackedSecrets:
            [
                "ASYNC_PIPELINE_TOKEN_7741",
                "OBFY_STREAM_REDUCER_INTERNAL"
            ],
            TrackedConstants: [7919, 104729, 424242]),

        new BenchmarkWorkload(
            Id: "json-reflection-dto",
            Name: "JSON & Reflection DTOs",
            Category: "Serialization Safety",
            Description: "System.Text.Json serialization round-trips, enums, records, and internal business validators.",
            SourceCode: """
                using System;
                using System.Collections.Generic;
                using System.Text.Json;
                using System.Text.Json.Serialization;
                using Obfy.Attributes;

                namespace Bench.JsonDto;

                public enum PlanTier { Free = 0, Pro = 1, Enterprise = 2 }

                public sealed class CustomerOrderDto
                {
                    [JsonPropertyName("order_id")]
                    public string OrderId { get; set; } = "";

                    [JsonPropertyName("tier")]
                    public PlanTier Tier { get; set; }

                    [JsonPropertyName("seats")]
                    public int Seats { get; set; }

                    [JsonPropertyName("tags")]
                    public List<string> Tags { get; set; } = new();
                }

                internal sealed class OrderFraudScorer
                {
                    private const string FraudHeaderMarker = "FRAUD_ENGINE_INTERNAL_KEY_901";
                    private const string RiskAuditChannel = "RISK_AUDIT_V4_CHANNEL";

                    [ObfyVirtualize]
                    internal int EvaluateRisk(int seats, int tierValue, int tagCount)
                    {
                        unchecked
                        {
                            int score = (seats * 13337) + (tierValue * 88177) + (tagCount * 4199);
                            return (score ^ 0x13579BDF) & 0xFFFFF;
                        }
                    }

                    internal string Summarize(CustomerOrderDto dto)
                    {
                        var risk = EvaluateRisk(dto.Seats, (int)dto.Tier, dto.Tags.Count);
                        return $"{dto.OrderId}:{dto.Tier}:{dto.Seats}:{risk}:{FraudHeaderMarker.Length + RiskAuditChannel.Length}";
                    }
                }

                [ObfyKeep]
                public static class BenchmarkEntry
                {
                    [ObfyKeep]
                    public static string Run()
                    {
                        var original = new CustomerOrderDto
                        {
                            OrderId = "ORD-2026-0091",
                            Tier = PlanTier.Enterprise,
                            Seats = 25,
                            Tags = new List<string> { "priority", "annual" }
                        };
                        var json = JsonSerializer.Serialize(original);
                        var roundTripped = JsonSerializer.Deserialize<CustomerOrderDto>(json)!;
                        var scorer = new OrderFraudScorer();
                        return scorer.Summarize(roundTripped) + "|" + json.Contains("\"order_id\":\"ORD-2026-0091\"");
                    }

                    [ObfyKeep]
                    public static long HotLoop(int iterations)
                    {
                        var scorer = new OrderFraudScorer();
                        long acc = 0;
                        for (int i = 0; i < iterations; i++)
                            acc += scorer.EvaluateRisk(i & 63, i % 3, i & 7);
                        return acc;
                    }
                }
                """,
            TrackedIdentifiers:
            [
                "OrderFraudScorer", "EvaluateRisk", "Summarize"
            ],
            TrackedSecrets:
            [
                "FRAUD_ENGINE_INTERNAL_KEY_901",
                "RISK_AUDIT_V4_CHANNEL"
            ],
            TrackedConstants: [13337, 88177, 4199, 0x13579BDF]),

        new BenchmarkWorkload(
            Id: "eh-structs-virtual",
            Name: "EH Filters, Structs & ByRef",
            Category: "CLR Edge Cases",
            Description: "Exception filters (when), finally blocks, custom structs, ref/out byrefs, Nullable<T>, and virtual dispatch.",
            SourceCode: """
                using System;
                using Obfy.Attributes;

                namespace Bench.EhStructs;

                internal struct AccumulatorState
                {
                    public int Sum;
                    public int Count;
                }

                internal interface ISignalTransform
                {
                    int ApplyTransform(int sample);
                }

                internal sealed class HarmonicTransform : ISignalTransform
                {
                    private const string CalibrationSecret = "HARMONIC_CALIBRATION_MATRIX_V3";

                    [ObfyVirtualize]
                    public int ApplyTransform(int sample)
                    {
                        unchecked
                        {
                            return ((sample * 297121) ^ 0x61C88647) & 0xFFFF;
                        }
                    }

                    internal int CalibrationLength => CalibrationSecret.Length;
                }

                internal sealed class SignalFaultHandler
                {
                    private const string FaultRecoveryMarker = "SIGNAL_FAULT_RECOVERY_INTERNAL";

                    [ObfyVirtualize]
                    internal int ProcessWithFilter(int input, ref AccumulatorState state, out int? optionalDelta)
                    {
                        int cleanupBonus = 0;
                        optionalDelta = null;
                        try
                        {
                            if (input < 0)
                                throw new InvalidOperationException("NEG:" + input);

                            state.Sum = unchecked(state.Sum + input * 65521);
                            state.Count++;
                            optionalDelta = input + 773;
                            return state.Sum & 0xFFFF;
                        }
                        catch (InvalidOperationException ex) when (ex.Message.StartsWith("NEG:", StringComparison.Ordinal))
                        {
                            state.Count += 2;
                            optionalDelta = 1999;
                            return 8191;
                        }
                        finally
                        {
                            cleanupBonus = 31337;
                            state.Sum = unchecked(state.Sum ^ cleanupBonus);
                        }
                    }

                    internal int MarkerLength => FaultRecoveryMarker.Length;
                }

                [ObfyKeep]
                public static class BenchmarkEntry
                {
                    [ObfyKeep]
                    public static string Run()
                    {
                        var transform = new HarmonicTransform();
                        ISignalTransform iface = transform;
                        var handler = new SignalFaultHandler();
                        var state = new AccumulatorState();

                        var r1 = handler.ProcessWithFilter(12, ref state, out var d1);
                        var r2 = handler.ProcessWithFilter(-5, ref state, out var d2);
                        var t = iface.ApplyTransform(r1 ^ r2);
                        return $"{r1}|{r2}|{d1}|{d2}|{state.Count}|{t}|{transform.CalibrationLength + handler.MarkerLength}";
                    }

                    [ObfyKeep]
                    public static long HotLoop(int iterations)
                    {
                        ISignalTransform iface = new HarmonicTransform();
                        long acc = 0;
                        for (int i = 0; i < iterations; i++)
                            acc += iface.ApplyTransform(i);
                        return acc;
                    }
                }
                """,
            TrackedIdentifiers:
            [
                "AccumulatorState", "ISignalTransform", "HarmonicTransform",
                "SignalFaultHandler", "ProcessWithFilter"
            ],
            TrackedSecrets:
            [
                "HARMONIC_CALIBRATION_MATRIX_V3",
                "SIGNAL_FAULT_RECOVERY_INTERNAL"
            ],
            TrackedConstants: [297121, 0x61C88647, 65521, 31337]),

        new BenchmarkWorkload(
            Id: "licensed-rasp-app",
            Name: "Licensed & RASP-Gated App",
            Category: "Commercial DRM + VM",
            Description: "Offline RSA-3072 [ObfyRequireLicense(Feature=\"pro\")] gates combined with VM virtualization.",
            SourceCode: """
                using System;
                using Obfy.Attributes;

                namespace Bench.LicensedApp;

                internal sealed class ProAnalyticsModule
                {
                    private const string ModelWeightsKey = "PRO_ANALYTICS_WEIGHTS_SECRET_4096";
                    private const string LicenseAuditSalt = "OBFY_PRO_GATE_SALT_2026";

                    [ObfyRequireLicense(Feature = "pro")]
                    [ObfyVirtualize]
                    internal int RunProForecast(int horizon, int baseline)
                    {
                        unchecked
                        {
                            int acc = baseline ^ 0x3C6EF372;
                            for (int i = 1; i <= horizon; i++)
                            {
                                acc = (acc * 1103515245) + (i * 12345);
                                acc ^= (acc >> 11);
                            }
                            return (acc + ModelWeightsKey.Length + LicenseAuditSalt.Length) & 0x7FFFFFFF;
                        }
                    }

                    [ObfyRequireLicense(Feature = "enterprise")]
                    internal int RunEnterpriseExport(int rows) => unchecked(rows * 918273);
                }

                [ObfyKeep]
                public static class BenchmarkEntry
                {
                    [ObfyKeep]
                    public static string Run()
                    {
                        var mod = new ProAnalyticsModule();
                        var forecast = mod.RunProForecast(12, 88412);
                        return $"pro:{forecast}";
                    }

                    [ObfyKeep]
                    public static long HotLoop(int iterations)
                    {
                        var mod = new ProAnalyticsModule();
                        long acc = 0;
                        int capped = Math.Min(iterations, 200);
                        for (int i = 0; i < capped; i++)
                            acc += mod.RunProForecast(4, i + 88412);
                        return acc;
                    }
                }
                """,
            TrackedIdentifiers:
            [
                "ProAnalyticsModule", "RunProForecast", "RunEnterpriseExport"
            ],
            TrackedSecrets:
            [
                "PRO_ANALYTICS_WEIGHTS_SECRET_4096",
                "OBFY_PRO_GATE_SALT_2026"
            ],
            TrackedConstants: [0x3C6EF372, 1103515245, 918273, 88412],
            EnableLicensing: true)
    ];
}
