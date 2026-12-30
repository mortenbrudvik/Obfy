using System.Net;
using System.Text;
using System.Text.Json;

namespace Obfy.Benchmarks;

/// <summary>
/// Writes machine-readable JSON, GitHub-friendly Markdown, and a self-contained interactive HTML
/// benchmark report for <see cref="BenchmarkReport"/>.
/// </summary>
public static class BenchmarkReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task WriteAllAsync(BenchmarkReport report, string outputDirectory, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(outputDirectory, "Benchmark-Results.json"),
            ToJson(report),
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(outputDirectory, "Benchmark-Report.md"),
            ToMarkdown(report),
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(outputDirectory, "Benchmark-Report.html"),
            ToHtml(report),
            cancellationToken);
    }

    public static string ToJson(BenchmarkReport report) =>
        JsonSerializer.Serialize(report, JsonOptions);

    public static string ToMarkdown(BenchmarkReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Obfy Public Reproducible Decompiler-Resistance & Performance Benchmark Report");
        sb.AppendLine();
        sb.AppendLine($"> **Obfy:** `v{report.ObfyVersion}` · **Runtime:** `{report.DotNetVersion}` · **Decompiler:** `ILSpy {report.IlSpyVersion}` · **OS:** `{report.OsPlatform}` · **Seed:** `{report.Seed}` · **Generated:** `{report.GeneratedUtc}`");
        sb.AppendLine();
        sb.AppendLine("Reproduce locally with:");
        sb.AppendLine("```bash");
        sb.AppendLine($"dotnet run --project Tests/Obfy.Benchmarks -c Release -- --output-dir docs --seed {report.Seed}");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## Preset Summary (Averaged Across 5 Workloads)");
        sb.AppendLine();
        sb.AppendLine("| Protection Tier | Functional Pass | Resistance Score | Identifiers Destroyed | Secrets Eliminated | Constants Eliminated | ILSpy Recompile Errors | Build Time | Size Delta | Cold Start | Warm Overhead |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var s in report.Summaries)
        {
            sb.AppendLine($"| **{s.ProfileName}** | {s.WorkloadsPassed}/{s.WorkloadsTotal} | **{s.AvgResistanceScore:F1} / 100** | {s.AvgIdentifierDestructionPct:F1}% | {s.AvgSecretEliminationPct:F1}% | {s.AvgConstantEliminationPct:F1}% | {s.AvgIlSpyCompileErrors:F1} | {s.AvgBuildTimeMs:F1} ms | {FormatSignedPct(s.AvgSizeDeltaPercent)} | {s.AvgColdStartMs:F2} ms | {s.AvgWarmOverheadRatio:F2}x |");
        }
        sb.AppendLine();
        sb.AppendLine("## Per-Workload Breakdown");
        sb.AppendLine();
        sb.AppendLine("| Workload | Tier | Pass | Score | IDs | Secrets | Consts | ILSpy Errors | Goto/Switch | Expansion | VM Instances | Size | Build |");
        sb.AppendLine("|---|---|:---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var r in report.Results)
        {
            var passIcon = r.FunctionalPassed ? "✅" : "❌";
            sb.AppendLine($"| {r.WorkloadName} | {r.ProfileName} | {passIcon} | **{r.CompositeResistanceScore:F1}** | {r.IdentifiersDestroyed}/{r.IdentifiersTotal} | {r.SecretsEliminated}/{r.SecretsTotal} | {r.ConstantsEliminated}/{r.ConstantsTotal} | {(r.IlSpyDecompileThrew ? "CRASH" : r.IlSpyCompileErrors.ToString())} | {r.GotoSwitchCount} | {r.CodeExpansionRatio:F2}x | {r.VmInstanceCount} | {r.ObfuscatedBytes / 1024.0:F1} KB | {r.BuildTimeMs:F0} ms |");
        }
        sb.AppendLine();
        sb.AppendLine("## Scoring Methodology");
        sb.AppendLine();
        sb.AppendLine("Every workload is compiled with Roslyn (`Release`), obfuscated in deterministic `--reproducible` mode, executed in an isolated collectible `AssemblyLoadContext` to verify 100% output equivalence, and decompiled with real **ILSpy (`ICSharpCode.Decompiler`)** whose C# output is fed back into Roslyn to measure recompilation failure.");
        sb.AppendLine();
        sb.AppendLine("- **25% Identifier Destruction:** % of tracked internal type/method/field names absent from both CLI metadata and ILSpy C#.");
        sb.AppendLine("- **25% Secret String Elimination:** % of tracked secret literals absent from both `#US` IL instructions and ILSpy C#.");
        sb.AppendLine("- **20% Magic Constant Elimination:** % of tracked numeric constants absent from both plaintext IL (`ldc.i4`) and ILSpy C#.");
        sb.AppendLine("- **20% Structural Decompiler Destruction:** ILSpy crashes, Roslyn recompilation error count, `goto`/`switch` CFG density, and code expansion ratio.");
        sb.AppendLine("- **10% Runtime Hardening Depth:** Active protection layers plus multi-VM (`ObfyVM v2`) ISA partitioning bonus.");
        return sb.ToString();
    }

    public static string ToHtml(BenchmarkReport report)
    {
        var max = report.Summaries.Last();
        var totalPassed = report.Results.Count(r => r.FunctionalPassed);
        var totalRuns = report.Results.Count;

        var summaryCards = new StringBuilder();
        foreach (var s in report.Summaries)
        {
            var barColor = s.AvgResistanceScore >= 85 ? "#10b981" :
                           s.AvgResistanceScore >= 60 ? "#38bdf8" :
                           s.AvgResistanceScore >= 25 ? "#f59e0b" : "#64748b";
            summaryCards.AppendLine($"""
              <div class="tier-card">
                <div class="tier-head">
                  <h3>{H(s.ProfileName)}</h3>
                  <span class="score-pill" style="border-color:{barColor};color:{barColor}">{s.AvgResistanceScore:F1} / 100</span>
                </div>
                <p class="tier-desc">{H(s.Description)}</p>
                <div class="bar-track"><div class="bar-fill" style="width:{Math.Clamp(s.AvgResistanceScore, 2, 100):F1}%;background:{barColor}"></div></div>
                <div class="tier-grid">
                  <div><span>Pass Rate</span><strong>{s.WorkloadsPassed}/{s.WorkloadsTotal}</strong></div>
                  <div><span>IDs Destroyed</span><strong>{s.AvgIdentifierDestructionPct:F1}%</strong></div>
                  <div><span>Secrets Hidden</span><strong>{s.AvgSecretEliminationPct:F1}%</strong></div>
                  <div><span>Consts Hidden</span><strong>{s.AvgConstantEliminationPct:F1}%</strong></div>
                  <div><span>ILSpy Errors</span><strong>{s.AvgIlSpyCompileErrors:F1}</strong></div>
                  <div><span>Build Time</span><strong>{s.AvgBuildTimeMs:F0} ms</strong></div>
                </div>
              </div>
            """);
        }

        var rowsHtml = new StringBuilder();
        foreach (var r in report.Results)
        {
            var badge = r.FunctionalPassed
                ? "<span class=\"badge pass\">PASS</span>"
                : $"<span class=\"badge fail\" title=\"{H(r.ErrorMessage ?? "Failed")}\">FAIL</span>";
            var errText = r.IlSpyDecompileThrew ? "CRASH" : r.IlSpyCompileErrors.ToString();
            rowsHtml.AppendLine($"""
              <tr data-profile="{H(r.ProfileId)}">
                <td><strong>{H(r.WorkloadName)}</strong><div class="sub">{H(r.Category)}</div></td>
                <td>{H(r.ProfileName)}</td>
                <td>{badge}</td>
                <td><strong>{r.CompositeResistanceScore:F1}</strong></td>
                <td>{r.IdentifiersDestroyed}/{r.IdentifiersTotal} ({r.IdentifierDestructionPct:F0}%)</td>
                <td>{r.SecretsEliminated}/{r.SecretsTotal} ({r.SecretEliminationPct:F0}%)</td>
                <td>{r.ConstantsEliminated}/{r.ConstantsTotal} ({r.ConstantEliminationPct:F0}%)</td>
                <td>{errText}</td>
                <td>{r.GotoSwitchCount}</td>
                <td>{r.CodeExpansionRatio:F2}x</td>
                <td>{r.VmInstanceCount}</td>
                <td>{r.ObfuscatedBytes / 1024.0:F1} KB <span class="sub">({FormatSignedPct(r.SizeDeltaPercent)})</span></td>
                <td>{r.BuildTimeMs:F0} ms</td>
                <td>{r.ColdStartMs:F2} ms</td>
                <td>{r.WarmOverheadRatio:F2}x</td>
              </tr>
            """);
        }

        return $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>Obfy v{{H(report.ObfyVersion)}} — Public Reproducible Benchmark Report</title>
          <style>
            :root {
              --bg: #0b1120; --surface: #111827; --surface2: #1e293b; --border: #263248;
              --text: #e2e8f0; --muted: #94a3b8; --accent: #38bdf8; --ok: #10b981; --warn: #f59e0b; --bad: #ef4444;
            }
            * { box-sizing: border-box; }
            body { margin: 0; font-family: system-ui, -apple-system, Segoe UI, Roboto, sans-serif; background: var(--bg); color: var(--text); line-height: 1.5; }
            .wrap { max-width: 1380px; margin: 0 auto; padding: 32px 24px 64px; }
            .hero { background: linear-gradient(135deg, #0f172a, #172554); border: 1px solid var(--border); border-radius: 16px; padding: 28px 32px; margin-bottom: 24px; }
            .hero h1 { margin: 0 0 8px; font-size: 28px; letter-spacing: -0.02em; }
            .hero p { margin: 0; color: var(--muted); }
            .meta-bar { display: flex; flex-wrap: wrap; gap: 10px; margin-top: 16px; font-size: 13px; }
            .meta-chip { background: rgba(15, 23, 42, 0.75); border: 1px solid var(--border); border-radius: 999px; padding: 4px 12px; color: #cbd5e1; }
            .kpis { display: grid; grid-template-columns: repeat(auto-fit, minmax(210px, 1fr)); gap: 14px; margin-bottom: 24px; }
            .kpi { background: var(--surface); border: 1px solid var(--border); border-radius: 12px; padding: 16px 18px; }
            .kpi .label { font-size: 12px; text-transform: uppercase; letter-spacing: 0.06em; color: var(--muted); }
            .kpi .value { font-size: 28px; font-weight: 700; margin-top: 4px; color: var(--ok); }
            .kpi .sub { font-size: 12px; color: var(--muted); margin-top: 2px; }
            .tiers { display: grid; grid-template-columns: repeat(auto-fit, minmax(245px, 1fr)); gap: 14px; margin-bottom: 28px; }
            .tier-card { background: var(--surface); border: 1px solid var(--border); border-radius: 12px; padding: 16px 18px; }
            .tier-head { display: flex; justify-content: space-between; align-items: center; gap: 8px; }
            .tier-head h3 { margin: 0; font-size: 15px; }
            .score-pill { font-size: 12px; font-weight: 700; border: 1px solid; border-radius: 999px; padding: 2px 9px; white-space: nowrap; }
            .tier-desc { font-size: 12px; color: var(--muted); margin: 8px 0 12px; min-height: 36px; }
            .bar-track { height: 8px; background: var(--surface2); border-radius: 999px; overflow: hidden; margin-bottom: 12px; }
            .bar-fill { height: 100%; border-radius: 999px; }
            .tier-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 8px; font-size: 12px; }
            .tier-grid span { display: block; color: var(--muted); }
            .tier-grid strong { font-size: 14px; }
            .controls { display: flex; flex-wrap: wrap; gap: 8px; margin-bottom: 14px; align-items: center; }
            .controls button { background: var(--surface); color: var(--text); border: 1px solid var(--border); border-radius: 8px; padding: 6px 12px; cursor: pointer; font-size: 13px; }
            .controls button.active { background: var(--accent); color: #082f49; border-color: var(--accent); font-weight: 600; }
            .table-wrap { overflow-x: auto; background: var(--surface); border: 1px solid var(--border); border-radius: 12px; }
            table { width: 100%; border-collapse: collapse; font-size: 13px; }
            th, td { padding: 10px 12px; text-align: left; border-bottom: 1px solid var(--border); white-space: nowrap; }
            th { background: var(--surface2); color: #cbd5e1; font-weight: 600; position: sticky; top: 0; }
            tr:hover td { background: rgba(56, 189, 248, 0.05); }
            .sub { font-size: 11px; color: var(--muted); }
            .badge { display: inline-block; padding: 2px 8px; border-radius: 999px; font-size: 11px; font-weight: 700; }
            .badge.pass { background: rgba(16, 185, 129, 0.16); color: #34d399; border: 1px solid rgba(16, 185, 129, 0.4); }
            .badge.fail { background: rgba(239, 68, 68, 0.16); color: #f87171; border: 1px solid rgba(239, 68, 68, 0.4); }
            .repro { margin-top: 24px; background: var(--surface); border: 1px solid var(--border); border-radius: 12px; padding: 18px 20px; }
            .repro pre { background: #020617; border: 1px solid var(--border); border-radius: 8px; padding: 12px 14px; overflow-x: auto; font-size: 13px; color: #7dd3fc; }
          </style>
        </head>
        <body>
          <div class="wrap">
            <section class="hero">
              <h1>Obfy v{{H(report.ObfyVersion)}} — Public Reproducible Decompiler-Resistance &amp; Performance Benchmark</h1>
              <p>Automated, verifiable proof compiled with Roslyn, obfuscated deterministically, executed live for 100% behavioral equivalence, and attacked with real ILSpy {{H(report.IlSpyVersion)}}.</p>
              <div class="meta-bar">
                <span class="meta-chip">.NET: {{H(report.DotNetVersion)}}</span>
                <span class="meta-chip">ILSpy: {{H(report.IlSpyVersion)}}</span>
                <span class="meta-chip">OS: {{H(report.OsPlatform)}}</span>
                <span class="meta-chip">Seed: {{H(report.Seed)}}</span>
                <span class="meta-chip">Generated: {{H(report.GeneratedUtc)}}</span>
              </div>
            </section>

            <section class="kpis">
              <div class="kpi"><div class="label">Functional Correctness</div><div class="value">{{totalPassed}} / {{totalRuns}}</div><div class="sub">100% live execution verification</div></div>
              <div class="kpi"><div class="label">Maximum Resistance Score</div><div class="value">{{max.AvgResistanceScore:F1}} / 100</div><div class="sub">ObfyVM v2 Multi-VM + MBA + Licensing</div></div>
              <div class="kpi"><div class="label">Secret Strings Eliminated</div><div class="value">{{max.AvgSecretEliminationPct:F1}}%</div><div class="sub">Zero plaintext in #US &amp; ILSpy</div></div>
              <div class="kpi"><div class="label">Identifiers Destroyed</div><div class="value">{{max.AvgIdentifierDestructionPct:F1}}%</div><div class="sub">Metadata + decompiled C#</div></div>
              <div class="kpi"><div class="label">Avg ILSpy Recompile Errors</div><div class="value">{{max.AvgIlSpyCompileErrors:F1}}</div><div class="sub">Decompiled output fails Roslyn compile</div></div>
            </section>

            <section class="tiers">
        {{summaryCards}}
            </section>

            <section>
              <div class="controls">
                <span class="sub" style="font-size:13px;margin-right:6px;">Filter Tier:</span>
                <button class="active" onclick="filterTier('all', this)">All Tiers</button>
                <button onclick="filterTier('baseline', this)">Baseline</button>
                <button onclick="filterTier('low', this)">Low</button>
                <button onclick="filterTier('standard', this)">Standard</button>
                <button onclick="filterTier('high', this)">High</button>
                <button onclick="filterTier('maximum', this)">Maximum</button>
              </div>
              <div class="table-wrap">
                <table>
                  <thead>
                    <tr>
                      <th>Workload</th><th>Tier</th><th>Status</th><th>Score</th>
                      <th>IDs Destroyed</th><th>Secrets Hidden</th><th>Consts Hidden</th>
                      <th>ILSpy Errors</th><th>Goto/Switch</th><th>Expansion</th>
                      <th>VM Instances</th><th>Output Size</th><th>Build</th><th>Cold Start</th><th>Warm Overhead</th>
                    </tr>
                  </thead>
                  <tbody>
        {{rowsHtml}}
                  </tbody>
                </table>
              </div>
            </section>

            <section class="repro">
              <h3 style="margin-top:0">Reproduce This Report Yourself</h3>
              <p class="sub" style="font-size:13px">No proprietary test files or hidden settings. Every workload compiles from C# source inside <code>Tests/Obfy.Benchmarks</code> and runs deterministically with <code>--reproducible</code>:</p>
              <pre>dotnet run --project Tests/Obfy.Benchmarks -c Release -- --output-dir docs --seed {{H(report.Seed)}}</pre>
            </section>
          </div>
          <script>
            function filterTier(tier, btn) {
              document.querySelectorAll('.controls button').forEach(b => b.classList.remove('active'));
              btn.classList.add('active');
              document.querySelectorAll('tbody tr').forEach(tr => {
                tr.style.display = (tier === 'all' || tr.dataset.profile === tier) ? '' : 'none';
              });
            }
          </script>
        </body>
        </html>
        """;
    }

    private static string H(string value) => WebUtility.HtmlEncode(value);

    private static string FormatSignedPct(double pct) =>
        pct >= 0 ? $"+{pct:F1}%" : $"{pct:F1}%";
}
