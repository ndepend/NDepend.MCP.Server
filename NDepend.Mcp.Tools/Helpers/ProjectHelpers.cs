using System.Diagnostics;
using NDepend.Analysis;
using NDepend.Path;
using NDepend.Project;

namespace NDepend.Mcp.Helpers {

    // what to know about the project baseline BEFORE loading it, see ProjectHelpers.GetBaselineState()
    public enum ProjectBaselineState {
        // No baseline to load: none configured, or it cannot be resolved (no analysis result stored yet for example).
        None,
        // The baseline .ndar file is on disk: it can be loaded.
        OnDisk,
        // The baseline is configured as a particular analysis result whose .ndar file is not on disk: loading it throws.
        FileMissing
    }

    public static class ProjectHelpers {


        public static bool TryGetNDependProjectFromPath(string filePath, out IAbsoluteFilePath? projectFilePath) {
            projectFilePath = null;
            if (!filePath.EndsWith(".ndproj", StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            string projectFilePathStr = filePath;
            if (projectFilePathStr.TryGetAbsoluteFilePath(out projectFilePath) &&
                projectFilePath.Exists) {
                return true;
            }

            // Check if there is a recent project with the same file name as the provided one (which is not an absolute path here)
            var projectManager = new NDependServicesProvider().ProjectManager;
            var projectRefs = projectManager.GetMostRecentlyUsedProjects();
            var projectRef = projectRefs.FirstOrDefault(p => p.ProjectFilePath.ToString()!.EndsWith(projectFilePathStr, StringComparison.OrdinalIgnoreCase));
            if (projectRef == null) {
                return false;
            }
            projectFilePath = projectRef.ProjectFilePath;
            return true;
        }


        // Show a dialog (run in the dedicated .NET Framework NDepend.Project.Chooser.exe process) to let the
        // user pick an NDepend project among the Most Recently Used ones. Returns its absolute path or null.
        public static async Task<IAbsoluteFilePath?> AskTheUserForNDependProjectAsync() {
            string? output = await RunProjectChooserAsync(null);
            if (output == null || !output.TryGetAbsoluteFilePath(out IAbsoluteFilePath? projectFilePath)) {
                return null;
            }
            return projectFilePath;
        }


        // Show a dialog (run in the dedicated .NET Framework NDepend.Project.Chooser.exe process) to let the
        // user pick one Visual Studio solution among the Most Recently Used ones.  Returns its absolute path or null.
        public static async Task<IAbsoluteFilePath?> AskTheUserForSolutionAsync() {
            string? output = await RunProjectChooserAsync("sln");
            if (string.IsNullOrWhiteSpace(output) || !output.TryGetAbsoluteFilePath(out IAbsoluteFilePath? solutionFilePath)) { return null; }
            return solutionFilePath;
        }


        // Factorized launch of NDepend.Project.Chooser.exe (a .NET Framework executable, because the underlying
        // NDepend API show-dialog methods only work on Windows + .NET Framework so far). The optional argument
        // selects which dialog the chooser shows ("sln" for Visual Studio solutions/projects, null for an
        // NDepend project). Returns the chooser standard output, or null if it cannot run or exits non-zero.
        private static async Task<string?> RunProjectChooserAsync(string? argument) {
            if (!OperatingSystem.IsWindows()) { return null; } // Show project dialog only works on Windows

            // Get the directory where .NET Core app is running
            string? coreAppDirectory = System.IO.Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if(coreAppDirectory == null) { return null; }

            // Resolve the chooser exe path relative to it
            // Not found in case of MCP HTTP server, only MCP Stdio server running on local can show a project choose form
            string projectChooserExePath = System.IO.Path.Combine(coreAppDirectory, "NDepend.Project.Chooser.exe");
            if(!File.Exists(projectChooserExePath)) { return null; }

            var processInfo = new ProcessStartInfo {
                FileName = projectChooserExePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = false
            };
            if (argument != null) { processInfo.ArgumentList.Add(argument); }

            using var process = Process.Start(processInfo);

            // Read the output
            string output = await process!.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (process.ExitCode != 0) { return null; }
            return output;
        }





        extension(IProject project) {
            // 19Nov2026: resolve the project baseline AND check that its .ndar file is on disk.
            // The API returns the reference of a baseline configured as a particular analysis result also when its
            // file is missing (the analysis can still download it from GitHub), and loading such a reference throws
            // an NDepend.Analysis.AnalysisException.
            // baselineRef is null only when None is returned.
            public ProjectBaselineState GetBaselineState(out IAnalysisResultRef? baselineRef) {
                if (project.BaselineDuringAnalysis.TryGetAnalysisResultRefToCompareWith(out IAnalysisResultRef baselineRefTmp) != TryGetAnalysisResultRefToCompareWithResult.DoCompareWith) {
                    baselineRef = null;
                    return ProjectBaselineState.None;
                }
                baselineRef = baselineRefTmp;
                return baselineRefTmp.AnalysisResultFilePath.Exists ? ProjectBaselineState.OnDisk : ProjectBaselineState.FileMissing;
            }

            internal IAnalysisResult RunAnalysisWithLog(ILogger logger, Action stopWatchingForNewAnalysisResultProc, Action<int>? reportProgressProc = null) {
                // Avoid the risk to load the analysis result about to be created by RunAnalysis()
                stopWatchingForNewAnalysisResultProc();
                return project.RunAnalysis(
                    log => {
                        switch (log.Category) {
                            case AnalysisLogCategory.Info: logger.LogInformation(log.Description); break;
                            case AnalysisLogCategory.Warning: logger.LogWarning(log.Description); break;
                            case AnalysisLogCategory.Error: logger.LogError(log.Description); break;
                        }
                    },
                    progressLog => {
                        reportProgressProc?.Invoke(progressLog.EstimatedPercentageDone);
                    });
            }

            internal IAnalysisResult RunAnalysisAndBuildReportWithLog(ILogger logger, Action stopWatchingForNewAnalysisResultProc, Action<int>? reportProgressProc = null) {
                // Avoid the risk to load the analysis result about to be created by RunAnalysis()
                stopWatchingForNewAnalysisResultProc();
                var analysisResult = project.RunAnalysisAndBuildReport(
                    log => {
                        switch (log.Category) {
                            case AnalysisLogCategory.Info: logger.LogInformation(log.Description); break;
                            case AnalysisLogCategory.Warning: logger.LogWarning(log.Description); break;
                            case AnalysisLogCategory.Error: logger.LogError(log.Description); break;
                        }
                    },
                    progressLog => {
                        reportProgressProc?.Invoke(progressLog.EstimatedPercentageDone);
                    });
                BrowserHelpers.OpenLocalHtml(analysisResult.AnalysisResultRef.ReportFilePath, logger);
                return analysisResult;
            }
        }
    }
}
