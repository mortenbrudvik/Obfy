using Obfy.Benchmarks;

var outputDir = "docs";
var seed = "obfy-benchmark-v2";
var iterations = 25000;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--output-dir" when i + 1 < args.Length:
            outputDir = args[++i];
            break;
        case "--seed" when i + 1 < args.Length:
            seed = args[++i];
            break;
        case "--iterations" when i + 1 < args.Length && int.TryParse(args[++i], out var parsed):
            iterations = Math.Max(100, parsed);
            break;
        case "--quick":
            iterations = 2000;
            break;
    }
}

Console.WriteLine($"Running Obfy Reproducible Benchmark Suite (seed={seed}, iterations={iterations})...");
var runner = new BenchmarkRunner();
var report = await runner.RunAsync(seed: seed, warmIterations: iterations);

await BenchmarkReportWriter.WriteAllAsync(report, outputDir);

Console.WriteLine();
Console.WriteLine($"{"Tier",-30} {"Pass",-6} {"Score",7} {"IDs",7} {"Secrets",8} {"Consts",8} {"Errors",7} {"Build",9} {"Warm",7}");
Console.WriteLine(new string('-', 98));
foreach (var s in report.Summaries)
{
    Console.WriteLine(
        $"{s.ProfileName,-30} {s.WorkloadsPassed}/{s.WorkloadsTotal,-4} {s.AvgResistanceScore,7:F1} {s.AvgIdentifierDestructionPct,6:F1}% {s.AvgSecretEliminationPct,7:F1}% {s.AvgConstantEliminationPct,7:F1}% {s.AvgIlSpyCompileErrors,7:F1} {s.AvgBuildTimeMs,7:F0}ms {s.AvgWarmOverheadRatio,6:F2}x");
}

Console.WriteLine();
Console.WriteLine($"Reports written to: {Path.GetFullPath(outputDir)}");

var failed = report.Results.Where(r => !r.FunctionalPassed).ToList();
if (failed.Count > 0)
{
    Console.Error.WriteLine($"ERROR: {failed.Count} workload benchmark(s) failed functional verification:");
    foreach (var f in failed)
        Console.Error.WriteLine($"  - {f.WorkloadName} [{f.ProfileName}]: {f.ErrorMessage}");
    return 1;
}

return 0;
