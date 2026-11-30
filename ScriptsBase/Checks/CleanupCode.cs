namespace ScriptsBase.Checks;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharedBase.Utilities;

/// <summary>
///   Runs JetBrains cleanup, batching full-solution checks by source directory.
/// </summary>
public class CleanupCode : JetBrainsCheck
{
    public const string FULL_NO_XML_PROFILE = "full_no_xml";

    public string CleanUpProfile { get; set; } = FULL_NO_XML_PROFILE;

    protected override async Task RunJetBrainsTool(CodeCheckRun runData, CancellationToken cancellationToken)
    {
        var oldDiff = await GitRunHelpers.Diff("./", cancellationToken, true, true, true);
        var maxJobs = Environment.ProcessorCount / 4 + 1;

        // Explicit includes can contain wildcard masks. Pass them unchanged to a single job.
        var batchIncludes = maxJobs > 1 && runData.OnlyCheckFiles == null ? GetBatchIncludes(runData, maxJobs) : [];
        if (batchIncludes.Length > 0)
        {
            if (!await RunBatches(runData, batchIncludes, cancellationToken))
                return;
        }
        else
        {
            var startInfo = CreateStartInfo(runData, JET_BRAINS_CACHE);
            AddJetbrainsToolRunIncludes(runData, startInfo);
            AddJetbrainsToolRunExcludes(runData.ExtraIgnoredJetbrainsCleanUpWildcards, startInfo);

            var result = await ProcessRunHelpers.RunProcessAsync(startInfo, cancellationToken,
                JET_BRAINS_CAPTURE_OUTPUT);
            if (result.ExitCode != 0)
            {
                ReportRunFailure(result, "cleanupcode", runData);
                return;
            }
        }

        var newDiff = await GitRunHelpers.Diff("./", cancellationToken, true, true, true);

        if (newDiff != oldDiff)
        {
            runData.ReportError("Code cleanup performed changes, please stage / check them before committing");
        }
        else
        {
            runData.OutputTextWithMutex("cleanupcode didn't detect any problems");
        }
    }

    private static List<string>[] GetBatchIncludes(CodeCheckRun runData, int maxJobs)
    {
        var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(runData.SolutionFile!))!;
        var directoryOptions = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        var fileOptions = new EnumerationOptions
        {
            AttributesToSkip = directoryOptions.AttributesToSkip,
            RecurseSubdirectories = true,
        };

        // Keep project folders together and split folders that only contain sources deeper in the tree.
        var folders = GetSourceDirectories(solutionDirectory, runData, directoryOptions)
            .SelectMany(d =>
                Directory.EnumerateFiles(d, "*.cs", directoryOptions).Any() ?
                    [d] :
                    GetSourceDirectories(d, runData, directoryOptions))
            .Select(d =>
            {
                var relativePath = Path.GetRelativePath(solutionDirectory, d).Replace(Path.DirectorySeparatorChar, '/');
                return (Mask: $"{relativePath}/**", FileCount: Directory.EnumerateFiles(d, "*.cs", fileOptions)
                    .Count(f => !runData.IsFileIgnored(Path.GetRelativePath(".", f)
                        .Replace(Path.DirectorySeparatorChar, '/'))));
            })
            .Where(f => f.FileCount > 0)
            .OrderByDescending(f => f.FileCount)
            .ThenBy(f => f.Mask, StringComparer.Ordinal)
            .ToArray();

        var batchCount = Math.Min(maxJobs, folders.Length + 1);
        var batches = new PriorityQueue<List<string>, int>(batchCount);
        for (int i = 0; i < batchCount; ++i)
        {
            batches.Enqueue([], 0);
        }

        foreach (var folder in folders)
        {
            batches.TryDequeue(out var includes, out var fileCount);
            includes!.Add(folder.Mask);
            batches.Enqueue(includes, fileCount + folder.FileCount);
        }

        // Assign everything else to the job with the lowest estimated workload.
        batches.Dequeue();
        return batches.UnorderedItems.Select(b => b.Element).ToArray();
    }

    private static IEnumerable<string> GetSourceDirectories(string parent, CodeCheckRun runData,
        EnumerationOptions directoryOptions)
    {
        return Directory.EnumerateDirectories(parent, "*", directoryOptions)
            .Where(d => Path.GetFileName(d).IndexOfAny(['*', '?', ';', '\\']) < 0)
            .Where(d => !runData.IsFileIgnored(Path.GetRelativePath(".", d).Replace(Path.DirectorySeparatorChar, '/') +
                "/"))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<int> RunProcess(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start dotnet");
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The dotnet tool launcher can have a child process still writing changes.
            try
            {
                process.Kill(true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }

            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }

        return process.ExitCode;
    }

    private async Task<bool> RunBatches(CodeCheckRun runData, List<string>[] batchIncludes,
        CancellationToken cancellationToken)
    {
        var batchCount = batchIncludes.Length + 1;
        runData.OutputInfoWithMutex($"Building once before running {batchCount} cleanupcode jobs");

        // Build under the JetBrains check's build mutex, then have all jobs reuse the build outputs.
        var build = new ProcessStartInfo("dotnet");
        build.ArgumentList.Add("build");
        build.ArgumentList.Add(runData.SolutionFile!);
        if (await RunProcess(build, cancellationToken) != 0)
        {
            runData.ReportError("Failed to build the solution for cleanupcode");
            return false;
        }

        var jobs = new List<Task<int>>(batchCount);
        for (int i = 0; i < batchIncludes.Length; ++i)
        {
            jobs.Add(RunBatch(runData, i, batchIncludes[i], runData.ExtraIgnoredJetbrainsCleanUpWildcards,
                cancellationToken));
        }

        // The final job covers everything outside the other jobs' masks, including files at the solution root.
        var remainingExcludes = runData.ExtraIgnoredJetbrainsCleanUpWildcards.Concat(batchIncludes.SelectMany(b => b));
        jobs.Add(RunBatch(runData, batchIncludes.Length, null, remainingExcludes, cancellationToken));

        var results = await Task.WhenAll(jobs);
        var failedJob = Array.FindIndex(results, r => r != 0);
        if (failedJob >= 0)
        {
            runData.ReportError(
                $"JetBrains cleanupcode job {failedJob + 1} failed with exit code {results[failedJob]}");
            return false;
        }

        return true;
    }

    private async Task<int> RunBatch(CodeCheckRun runData, int index, List<string>? includes,
        IEnumerable<string> excludes, CancellationToken cancellationToken)
    {
        var startInfo = CreateStartInfo(runData, Path.Combine(JET_BRAINS_CACHE, $"cleanup-{index}"));
        startInfo.ArgumentList.Add("--no-build");

        if (includes != null)
            startInfo.ArgumentList.Add($"--include={string.Join(';', includes)}");

        AddJetbrainsToolRunExcludes(excludes, startInfo);

        return await RunProcess(startInfo, cancellationToken);
    }

    private ProcessStartInfo CreateStartInfo(CodeCheckRun runData, string cacheDirectory)
    {
        var startInfo = new ProcessStartInfo("dotnet");
        startInfo.ArgumentList.Add("tool");
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("jb");
        startInfo.ArgumentList.Add("cleanupcode");
        startInfo.ArgumentList.Add(runData.SolutionFile!);
        startInfo.ArgumentList.Add($"--profile={CleanUpProfile}");
        startInfo.ArgumentList.Add($"--caches-home={cacheDirectory}");

        return startInfo;
    }
}
