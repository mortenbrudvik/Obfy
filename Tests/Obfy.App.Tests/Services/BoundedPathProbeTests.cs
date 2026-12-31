using System.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Obfy.App.Services;
using Obfy.App.Sessions;
using Obfy.App.Tests.Common;
using Shouldly;

namespace Obfy.App.Tests.Services;

public sealed class BoundedPathProbeTests
{
    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan delta) => _now += delta;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class CountingProbe(Func<string, FileSystemInfo?> resolveLink) : IPathProbe
    {
        public List<string> LinkProbes { get; } = [];

        public bool FileExists(string path) => File.Exists(path);

        public bool DirectoryExists(string path) => Directory.Exists(path);

        public FileSystemInfo? ResolveLinkTarget(string path)
        {
            LinkProbes.Add(path);
            return resolveLink(path);
        }
    }

    [Fact]
    public void ResolveLinkTarget_WhenStalled_TimesOutAndReturnsNull()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var probe = new BoundedPathProbe(
            timeout: TimeSpan.FromMilliseconds(40),
            timedOutCooldown: TimeSpan.FromSeconds(30),
            resolveLink: _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return new DirectoryInfo(Path.GetTempPath());
            });

        try
        {
            var target = probe.ResolveLinkTarget(@"\\dead-server\share\file.dll");
            target.ShouldBeNull();
            entered.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task ResolveLinkTarget_DeduplicatesConcurrentInFlightProbes()
    {
        using var entered = new ManualResetEventSlim();
        using var joined = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var probeCalls = 0;
        var expected = new DirectoryInfo(Path.GetTempPath());

        var probe = new BoundedPathProbe(
            timeout: TimeSpan.FromSeconds(15),
            timedOutCooldown: TimeSpan.FromSeconds(30),
            resolveLink: _ =>
            {
                Interlocked.Increment(ref probeCalls);
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return expected;
            })
        {
            OnJoinedInFlight = joined.Set
        };

        try
        {
            var first = Task.Factory.StartNew(
                () => probe.ResolveLinkTarget(@"C:\shared\file.dll"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            entered.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            var second = Task.Factory.StartNew(
                () => probe.ResolveLinkTarget(@"C:\SHARED\file.dll"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            joined.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            probeCalls.ShouldBe(1);

            release.Set();
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20));
            results[0].ShouldBeSameAs(expected);
            results[1].ShouldBeSameAs(expected);
            probeCalls.ShouldBe(1);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void ResolveLinkTarget_AfterTimeout_HonorsCooldownThenRecovers()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        using var firstEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var block = true;
        var probeCalls = 0;
        var expected = new FileInfo(typeof(BoundedPathProbeTests).Assembly.Location);

        var probe = new BoundedPathProbe(
            timeout: TimeSpan.FromMilliseconds(50),
            timedOutCooldown: TimeSpan.FromSeconds(30),
            timeProvider: time,
            resolveLink: _ =>
            {
                Interlocked.Increment(ref probeCalls);
                if (Volatile.Read(ref block))
                {
                    firstEntered.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                    return null;
                }

                return expected;
            },
            timeoutProvider: () => Volatile.Read(ref block)
                ? TimeSpan.FromMilliseconds(50)
                : TimeSpan.FromSeconds(15));

        try
        {
            probe.ResolveLinkTarget(@"\\dead-server\share\a.dll").ShouldBeNull();
            firstEntered.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            probeCalls.ShouldBe(1);

            // Within cooldown: immediately returns fallback without scheduling another probe.
            time.Advance(TimeSpan.FromSeconds(10));
            probe.ResolveLinkTarget(@"\\dead-server\share\a.dll").ShouldBeNull();
            probeCalls.ShouldBe(1);

            // Cooldown expires and stalled share finishes recovering.
            Volatile.Write(ref block, false);
            release.Set();
            probe.WaitForInFlightProbes(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            time.Advance(TimeSpan.FromSeconds(25));

            probe.ResolveLinkTarget(@"\\dead-server\share\a.dll").ShouldBeSameAs(expected);
            probeCalls.ShouldBe(2);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void FileExists_WhenProbeThrowsSecurityException_ReturnsFalse()
    {
        var probe = new BoundedPathProbe(
            timeout: TimeSpan.FromSeconds(10),
            timedOutCooldown: TimeSpan.FromSeconds(10),
            fileExists: _ => throw new SecurityException("denied"));

        probe.FileExists(@"C:\restricted\secret.dll").ShouldBeFalse();
    }

    [Fact]
    public void OutputCollisions_Find_CachesRepeatedAncestorDirectoryLinkProbes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"CollisionCache_{Guid.NewGuid():N}");
        var sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);
        try
        {
            var a = Path.Combine(sub, "a.dll");
            var b = Path.Combine(sub, "b.dll");
            var outFolder = Path.Combine(root, "out");
            Directory.CreateDirectory(outFolder);
            File.WriteAllBytes(a, []);
            File.WriteAllBytes(b, []);

            var probe = new CountingProbe(_ => null);
            using var session = new InputSession(new FakeSettings(), null, new FakeShell(), null, NullLogger<InputSession>.Instance, TimeSpan.Zero, probe);
            session.AddPaths([a, b]);
            session.SetOutputFolder(outFolder);

            var runInput = session.CaptureRun(merge: false);

            runInput.Collision.ShouldBeNull();
            probe.LinkProbes.Count(p => string.Equals(p, sub, StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
            probe.LinkProbes.Count(p => string.Equals(p, root, StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FileExists_ConcurrentProbesWithRapidEntryRemoval_AllReturnExpectedResult()
    {
        var probe = new BoundedPathProbe(
            timeout: TimeSpan.FromSeconds(15),
            timedOutCooldown: TimeSpan.FromSeconds(30),
            fileExists: _ => true);

        var workers = Enumerable.Range(0, 8)
            .Select(_ => Task.Factory.StartNew(() =>
            {
                for (var i = 0; i < 100; i++)
                    probe.FileExists(@"C:\concurrent\probe.dll").ShouldBeTrue();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));
    }
}
