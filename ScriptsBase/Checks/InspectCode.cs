namespace ScriptsBase.Checks;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Sarif;
using SharedBase.Utilities;

public class InspectCode : JetBrainsCheck
{
    public const string InspectResultFile = "inspect_results.json";

    private string? lastLoadedFileForReporting;
    private string lastLoadedFileReportingData = string.Empty;

    private bool showFullFilePathsForErrors = true;

    /// <summary>
    ///   Regex version of <see cref="InspectCodeIgnoredFilesWildcards"/> these must be kept up to date
    /// </summary>
    public static IEnumerable<Regex> InspectCodeIgnoredFiles { get; } = new List<Regex>
    {
        new(@".*\.min\.css"),
        new(@".*\.dll"),
    };

    /// <summary>
    ///   Wildcard version of <see cref="InspectCodeIgnoredFiles"/>
    /// </summary>
    public static IEnumerable<string> InspectCodeIgnoredFilesWildcards { get; } = new List<string>
    {
        new("*.min.css"),
        new("*.dll"),
    };

    public void DisableFullPathPrinting()
    {
        showFullFilePathsForErrors = false;
    }

    protected override async Task RunJetBrainsTool(CodeCheckRun runData, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("dotnet");
        startInfo.ArgumentList.Add("tool");
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("jb");
        startInfo.ArgumentList.Add("inspectcode");
        startInfo.ArgumentList.Add(runData.SolutionFile!);
        startInfo.ArgumentList.Add("-f=sarif");
        startInfo.ArgumentList.Add($"-o={InspectResultFile}");
        startInfo.ArgumentList.Add($"--caches-home={JET_BRAINS_CACHE}");

        if (OperatingSystem.IsWindows())
        {
            runData.OutputWarningWithMutex(
                "NOTE: on Windows this JetBrains check can't build while the scripts are in use currently. " +
                "Run a separate manual compile before this check if you want fully accurate results.");
            startInfo.ArgumentList.Add("--no-build");
        }
        else
        {
            startInfo.ArgumentList.Add("--build");
        }

        AddJetbrainsToolRunIncludes(runData, startInfo);

        // TODO: add files not specified to be checked in CodeCheckRun if any files are specified as not checked
        // if that's a good idea
        AddJetbrainsToolRunExcludes(
            InspectCodeIgnoredFilesWildcards.Concat(runData.ExtraIgnoredJetbrainsInspectWildcards), startInfo);

        var result = await ProcessRunHelpers.RunProcessAsync(startInfo, cancellationToken, JET_BRAINS_CAPTURE_OUTPUT);

        if (result.ExitCode != 0)
        {
            ReportRunFailure(result, "inspectcode", runData);
            return;
        }

        if (!File.Exists(InspectResultFile))
        {
            runData.ReportError("JetBrains inspectcode didn't create expected results file");
            return;
        }

        var issuesFound = false;

        var log = SarifLog.Load(InspectResultFile);

        foreach (var sarifResult in log.Results())
        {
            if (sarifResult.Level < FailureLevel.Warning)
                continue;

            var rule = sarifResult.GetRule();
            var text = sarifResult.GetMessageText(rule);

            if (IsAlwaysIgnoredJetBrainsIssue(sarifResult.RuleId, text))
                continue;

            if (!issuesFound)
            {
                runData.ReportError("Code inspection detected issues:");
                issuesFound = true;
            }

            var locationFound = false;

            foreach (var location in sarifResult.Locations?.Select(l => l.PhysicalLocation) ??
                     Enumerable.Empty<PhysicalLocation>())
            {
                if (location.ArtifactLocation?.Uri == null)
                    continue;

                locationFound = true;

                if (!location.ArtifactLocation.TryReconstructAbsoluteUri(sarifResult.Run.OriginalUriBaseIds,
                        out var resolvedUri))
                {
                    runData.OutputWarningWithMutex(
                        $"Failed to resolve error absolute URI: {location.ArtifactLocation.Uri}");
                    resolvedUri = location.ArtifactLocation.Uri;
                }

                var file = resolvedUri.ToString();
                file = RemovePotentialFilePrefix(file);

                var reportFile = showFullFilePathsForErrors ?
                    file :
                    RemovePotentialFilePrefix(location.ArtifactLocation.Uri.ToString());

                var region = location.Region;

                // Some issues (for example file-level ones) don't have a line associated with them
                var line = region is { StartLine: > 0 } ? region.StartLine.ToString() : "(unknown line)";

                runData.OutputErrorWithMutex($"{reportFile}:{line} {text} type: {sarifResult.RuleId}");

                if (region == null)
                    continue;

                // TODO: determine if the offset counts "\r\n" as one or two characters
                var offsetStart = region.CharOffset;
                var length = region.CharLength;

                PrepareFileForReporting(file);

                if (length < 1 || offsetStart < 0 || lastLoadedFileReportingData.Length < offsetStart + length)
                {
                    runData.OutputWarningWithMutex(
                        $"Offset ({offsetStart}) specified in previous error could not be read in the file");
                }
                else
                {
                    // TODO: could probably display the entire line with a second line underline highlighting the error
                    //  to make the context clearer
                    var code = lastLoadedFileReportingData.Substring(offsetStart, length);

                    runData.OutputTextWithMutex(
                        $"Offending code (offset {offsetStart}) for previous message: '{code}'");
                }
            }

            if (!locationFound)
            {
                runData.OutputErrorWithMutex(
                    $"Problem with no physical location detected: {text} type: {sarifResult.RuleId}");

                var logicalLocations = sarifResult.Locations?.SelectMany(l =>
                        l.LogicalLocations ?? Enumerable.Empty<LogicalLocation>())
                    .Select(l => l.FullyQualifiedName ?? l.Name).Where(n => !string.IsNullOrEmpty(n)).ToList();

                if (logicalLocations is { Count: > 0 })
                {
                    runData.OutputTextWithMutex($"Logical location(s): {string.Join(", ", logicalLocations)}");
                }
            }

            try
            {
                runData.OutputTextWithMutex(rule.FullDescription.Text);
            }
            catch (Exception)
            {
                runData.OutputTextWithMutex("Rule has no full description");
            }

            string? helpUriString = null;
            try
            {
                if (rule.HelpUri != null)
                {
                    helpUriString = rule.HelpUri.ToString();
                    runData.OutputTextWithMutex(helpUriString);
                }
            }
            catch (Exception e)
            {
                runData.OutputWarningWithMutex("Trying to read help URI resulted in an exception: " + e);
            }

            if (rule.Help != null && rule.Help.Text != helpUriString)
            {
                runData.OutputTextWithMutex(rule.Help.Text);
            }
        }

        if (issuesFound)
        {
            runData.OutputErrorWithMutex($"Code inspection detected issues, see {InspectResultFile}");
        }
        else
        {
            runData.OutputTextWithMutex("inspectcode didn't detect any problems");
        }

        ClearFileLoadedForReporting();
    }

    private static string RemovePotentialFilePrefix(string file)
    {
        return file.StartsWith("file://") ? file.Substring("file://".Length) : file;
    }

    /// <summary>
    ///   Returns true for known problematic checks that JetBrains reports that cannot be fixed
    /// </summary>
    /// <param name="ruleId">The type of problem to check</param>
    /// <param name="message">The message of the problem</param>
    /// <returns>True if the error should be always ignored</returns>
    private bool IsAlwaysIgnoredJetBrainsIssue(string ruleId, string message)
    {
        // TODO: are new ignores needed?
        _ = ruleId;
        _ = message;

        return false;
    }

    private void PrepareFileForReporting(string path)
    {
        if (lastLoadedFileForReporting == path)
            return;

        lastLoadedFileForReporting = path;

        lastLoadedFileReportingData = File.ReadAllText(path, Encoding.UTF8);
    }

    private void ClearFileLoadedForReporting()
    {
        lastLoadedFileForReporting = null;

        lastLoadedFileReportingData = string.Empty;
    }
}
