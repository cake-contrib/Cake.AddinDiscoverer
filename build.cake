// Install tools.
#tool dotnet:?package=GitVersion.Tool&version=7.0.2


///////////////////////////////////////////////////////////////////////////////
// ARGUMENTS
///////////////////////////////////////////////////////////////////////////////

var target = Argument<string>("target", "Default");
var configuration = Argument<string>("configuration", "Release");
var clearCache = Argument<bool>("clearcache", false);


///////////////////////////////////////////////////////////////////////////////
// GLOBAL VARIABLES
///////////////////////////////////////////////////////////////////////////////

var appName = "Cake.AddinDiscoverer";
var gitHubRepo = "Cake.AddinDiscoverer";

var gitHubToken = Argument<string>("GITHUB_TOKEN", EnvironmentVariable("GITHUB_TOKEN"));
var gitHubUserName = Argument<string>("GITHUB_USERNAME", EnvironmentVariable("GITHUB_USERNAME"));
var gitHubPassword = Argument<string>("GITHUB_PASSWORD", EnvironmentVariable("GITHUB_PASSWORD"));

var sourceFolder = "./Source/";
var outputDir = "./artifacts/";
var publishDir = $"{outputDir}Publish/";

var buildBranch = Context.GetBuildBranch();
var repoName = Context.GetRepoName();

var versionInfo = (GitVersion)null; // Will be calculated in SETUP

var cakeVersion = typeof(ICakeContext).Assembly.GetName().Version.ToString();
var isLocalBuild = BuildSystem.IsLocalBuild;
var isMainBranch = StringComparer.OrdinalIgnoreCase.Equals("main", buildBranch);
var isPullRequest = BuildSystem.AppVeyor.Environment.PullRequest.IsPullRequest;

// The terminal logger introduced but turned off by default in .NET8 and turned on by default in .NET9
// doesn't work right on Linux and causes a lot of noise in the build log on Ubuntu in AppVeyor.
// As of March 2025, the terminal logger doesn't seem to work right on Windows in AppVeyor either.
// Therefore I am enabling it when building on my machine and turning it off in any other environment.
var terminalLogger = (isLocalBuild && IsRunningOnWindows()) ? "on" : "off";


///////////////////////////////////////////////////////////////////////////////
// SETUP / TEARDOWN
///////////////////////////////////////////////////////////////////////////////

Setup(context =>
{
	if (!isLocalBuild && context.Log.Verbosity != Verbosity.Diagnostic)
	{
		Information("Increasing verbosity to diagnostic.");
		context.Log.Verbosity = Verbosity.Diagnostic;
	}

	Information("Calculating version info...");
	if (!DirectoryExists(outputDir)) CreateDirectory(outputDir);
	versionInfo = GitVersion(new GitVersionSettings()
	{
		UpdateAssemblyInfo = false,
		OutputType = GitVersionOutput.Json,
		Verbosity = GitVersionVerbosity.Diagnostic,
		LogFilePath = MakeAbsolute(File($"{outputDir}gitversion.json.log")).FullPath,
		MinToolVersion = 7,
	});

	Information("Building version {0} of {1} ({2}, {3}) using version {4} of Cake",
		versionInfo.LegacySemVerPadded,
		appName,
		configuration,
		target,
		cakeVersion
	);

	Information("Variables:\r\n\tLocalBuild: {0}\r\n\tIsMainBranch: {1}\r\n\tIsPullRequest: {2}",
		isLocalBuild,
		isMainBranch,
		isPullRequest
	);

	if (!string.IsNullOrEmpty(gitHubToken))
	{
		Information("GitHub Info:\r\n\tRepo: {0}\r\n\tUserName: {1}\r\n\tToken: {2}",
			gitHubRepo,
			gitHubUserName,
			new string('*', gitHubToken.Length)
		);
	}
	else
	{
		Information("GitHub Info:\r\n\tRepo: {0}\r\n\tUserName: {1}\r\n\tPassword: {2}",
			gitHubRepo,
			gitHubUserName,
			string.IsNullOrEmpty(gitHubPassword) ? "[NULL]" : new string('*', gitHubPassword.Length)
		);
	}
});

Teardown(context =>
{
	// Executed AFTER the last task.
	Information("Finished running tasks.");
});


///////////////////////////////////////////////////////////////////////////////
// TASK DEFINITIONS
///////////////////////////////////////////////////////////////////////////////

Task("AppVeyor-Build_Number")
	.WithCriteria(() => AppVeyor.IsRunningOnAppVeyor)
	.Does(() =>
{
	GitVersion(new GitVersionSettings()
	{
		UpdateAssemblyInfo = false,
		OutputType = GitVersionOutput.BuildServer,
		Verbosity = GitVersionVerbosity.Quiet,
		LogFilePath = MakeAbsolute(File($"{outputDir}gitversion.BuildServer.log")).FullPath,
		MinToolVersion = 7,
	});
});

Task("Clean")
	.IsDependentOn("AppVeyor-Build_Number")
	.Does(() =>
{
	// Clean solution directories.
	Information("Cleaning {0}", sourceFolder);
	CleanDirectories($"{sourceFolder}*/bin/{configuration}");
	CleanDirectories($"{sourceFolder}*/obj/{configuration}");

	// Clean previous artifacts
	Information("Cleaning {0}", outputDir);
	if (DirectoryExists(outputDir)) SafeCleanDirectory(outputDir, false);
	else CreateDirectory(outputDir);
});

Task("Restore-NuGet-Packages")
	.IsDependentOn("Clean")
	.Does(() =>
{
	DotNetRestore(sourceFolder, new DotNetRestoreSettings
	{
		Runtime = "win-x64",
		Sources = new[] { "https://api.nuget.org/v3/index.json", },
		ArgumentCustomization = args => args
			.Append($"-tl:{terminalLogger}")
	});
});

Task("Build")
	.IsDependentOn("Restore-NuGet-Packages")
	.Does(() =>
{
	DotNetBuild($"{sourceFolder}{appName}.slnx", new DotNetBuildSettings
	{
		Configuration = configuration,
		NoRestore = true,
		MSBuildSettings = new DotNetMSBuildSettings
		{
			Version = versionInfo.SemVer,
			AssemblyVersion = versionInfo.MajorMinorPatch,
			FileVersion = versionInfo.MajorMinorPatch,
			InformationalVersion = versionInfo.InformationalVersion,
			ContinuousIntegrationBuild = true
		},
		ArgumentCustomization = args => args
			.Append($"/p:SemVer={versionInfo.LegacySemVerPadded}")
			.Append($"-tl:{terminalLogger}")
	});
});

Task("Publish")
	.IsDependentOn("Build")
	.Does(() =>
{
	DotNetPublish($"{sourceFolder}{appName}.slnx", new DotNetPublishSettings
	{
		Configuration = configuration,
		NoBuild = true,
		NoRestore = true,
		PublishSingleFile = false, // It's important NOT to publish to single file otherwise some assemblies such as Cake.Core and Cake.common would not be available to the MetadataLoadContext in the Analyze step
		ArgumentCustomization = args => args
			.Append($"/p:PublishDir={MakeAbsolute(Directory(publishDir)).FullPath}") // Avoid warning NETSDK1194: The "--output" option isn't supported when building a solution.
			.Append($"-tl:{terminalLogger}")
	});
});

Task("Run")
	.IsDependentOn("Publish")
	.WithCriteria(() => isLocalBuild || !isPullRequest)
	.Does(() =>
{
	var args = new ProcessArgumentBuilder()
		.AppendSwitchQuoted("-t", outputDir) // "Folder where temporary files (including reports) are saved."
		.AppendSwitchQuoted("-u", gitHubUserName) // "Github username."
		.AppendSwitchQuotedSecret("-p", gitHubPassword); // "Github password."

	if (clearCache) args.Append("-c");
	if (isMainBranch)
	{
		args.Append("-e"); // "Generate the Excel report and write to a file."
		args.Append("-k"); // "Update addin references in CakeRecipe."
		args.Append("-m"); // "Generate the Markdown report and write to a file."
		args.Append("-n"); // "Synchronize the list of contributors."
		args.Append("-r"); // "Commit reports and other files to cake-contrib repo."
		args.Append("-s"); // "Synchronize the yaml files on Cake's web site with the packages discovered on NuGet."
	}
	else
	{
		args.Append("-e"); // "Generate the Excel report and write to a file."
		args.Append("-m"); // "Generate the Markdown report and write to a file."
	}

	Context.ExecuteCommand(new FilePath($"{publishDir}{appName}.exe"), args);
});

Task("Upload-Artifacts")
	.IsDependentOn("Run")
	.WithCriteria(() => AppVeyor.IsRunningOnAppVeyor)
	.Does(() =>
{
	var artifacts = new string[]
	{
		 "Audit.xlsx",
		 "Analysis_result.json",
		 "Analysis_result.zip",
		 "gitversion.json.log",
		 "gitversion.buildserver.log",
	};

	foreach (var artifact in artifacts)
	{
		var path = $"{outputDir}{appName}/{artifact}";
		if (FileExists(path))
		{
			AppVeyor.UploadArtifact(path);
		}
	}
});


///////////////////////////////////////////////////////////////////////////////
// TARGETS
///////////////////////////////////////////////////////////////////////////////

Task("AppVeyor")
	.IsDependentOn("Upload-Artifacts");

Task("Default")
	.IsDependentOn("Run");


///////////////////////////////////////////////////////////////////////////////
// EXECUTION
///////////////////////////////////////////////////////////////////////////////

RunTarget(target);



///////////////////////////////////////////////////////////////////////////////
// PRIVATE METHODS
///////////////////////////////////////////////////////////////////////////////
static string TrimStart(this string source, string value, StringComparison comparisonType)
{
	if (source == null)
	{
		throw new ArgumentNullException(nameof(source));
	}

	int valueLength = value.Length;
	int startIndex = 0;
	while (source.IndexOf(value, startIndex, comparisonType) == startIndex)
	{
		startIndex += valueLength;
	}

	return source.Substring(startIndex);
}

static IDisposable GetDisposableVerbosity(this ICakeContext context, Verbosity verbosity)
{
	return verbosity switch
	{
		Verbosity.Diagnostic => context.DiagnosticVerbosity(),
		Verbosity.Minimal => context.MinimalVerbosity(),
		Verbosity.Normal => context.NormalVerbosity(),
		Verbosity.Quiet => context.QuietVerbosity(),
		Verbosity.Verbose => context.VerboseVerbosity(),
		_ => throw new ArgumentOutOfRangeException(nameof(verbosity), $"Unknown verbosity: {verbosity}"),
	}; 
}

static List<string> ExecuteCommand(this ICakeContext context, FilePath exe, string args, bool captureStandardOutput = false, Verbosity verbosity = Verbosity.Diagnostic)
{
	return context.ExecuteCommand(exe, new ProcessArgumentBuilder().Append(args), captureStandardOutput, verbosity);
}

static List<string> ExecuteCommand(this ICakeContext context, FilePath exe, ProcessArgumentBuilder argsBuilder, bool captureStandardOutput = false, Verbosity verbosity = Verbosity.Diagnostic)
{
	using (context.GetDisposableVerbosity(verbosity))
	{
		var processResult = context.StartProcess(
			exe,
			new ProcessSettings()
			{
				Arguments = argsBuilder,
				RedirectStandardOutput = captureStandardOutput,
				RedirectStandardError= true
			},
			out var redirectedOutput,
			out var redirectedError
		);
		
		if (processResult != 0 || redirectedError.Count() > 0)
		{
			var errorMsg = string.Join(Environment.NewLine, redirectedError.Where(s => !string.IsNullOrWhiteSpace(s)));
			var innerException = !string.IsNullOrEmpty(errorMsg) ? new Exception(errorMsg) : null;
			throw new Exception($"{exe} did not complete successfully. Result code: {processResult}", innerException);
		}
		
		return (redirectedOutput ?? Array.Empty<string>()).ToList();
	}
}

static List<string> ExecGitCmd(this ICakeContext context, string cmd)
{
    var gitExe = context.Tools.Resolve(context.IsRunningOnWindows() ? "git.exe" : "git");
    return context.ExecuteCommand(gitExe, cmd, true);
}

static string GetBuildBranch(this ICakeContext context)
{
    var buildSystem = context.BuildSystem();
    string repositoryBranch = null;

    if (buildSystem.IsRunningOnAppVeyor) repositoryBranch = buildSystem.AppVeyor.Environment.Repository.Branch;
    else if (buildSystem.IsRunningOnAzurePipelines) repositoryBranch = buildSystem.AzurePipelines.Environment.Repository.SourceBranchName;
    else if (buildSystem.IsRunningOnBamboo) repositoryBranch = buildSystem.Bamboo.Environment.Repository.Branch;
    else if (buildSystem.IsRunningOnBitbucketPipelines) repositoryBranch = buildSystem.BitbucketPipelines.Environment.Repository.Branch;
    else if (buildSystem.IsRunningOnBitrise) repositoryBranch = buildSystem.Bitrise.Environment.Repository.GitBranch;
    else if (buildSystem.IsRunningOnGitHubActions) repositoryBranch = buildSystem.GitHubActions.Environment.Workflow.Ref.Replace("refs/heads/", "");
    else if (buildSystem.IsRunningOnGitLabCI) repositoryBranch = buildSystem.GitLabCI.Environment.Build.RefName;
    else if (buildSystem.IsRunningOnTeamCity) repositoryBranch = buildSystem.TeamCity.Environment.Build.BranchName;
    else if (buildSystem.IsRunningOnTravisCI) repositoryBranch = buildSystem.TravisCI.Environment.Build.Branch;
	else repositoryBranch = ExecGitCmd(context, "rev-parse --abbrev-ref HEAD").Single();

    return repositoryBranch;
}

static string GetRepoName(this ICakeContext context)
{
    var buildSystem = context.BuildSystem();

    if (buildSystem.IsRunningOnAppVeyor) return buildSystem.AppVeyor.Environment.Repository.Name;
    else if (buildSystem.IsRunningOnAzurePipelines) return buildSystem.AzurePipelines.Environment.Repository.RepoName;
    else if (buildSystem.IsRunningOnTravisCI) return buildSystem.TravisCI.Environment.Repository.Slug;
    else if (buildSystem.IsRunningOnGitHubActions) return buildSystem.GitHubActions.Environment.Workflow.Repository;

	var originUrl = ExecGitCmd(context, "config --get remote.origin.url").Single();
	var parts = originUrl.Split('/', StringSplitOptions.RemoveEmptyEntries);
	return $"{parts[parts.Length - 2]}/{parts[parts.Length - 1].Replace(".git", "")}";
}

// Clean previous artifacts and make sure to preserve the content
// of folders that are used as cache (such as "packages", "analysis"
// and "archives"). Do not use Cake's "CleanDirectories" alias because
// there is no way to exclude a sub folder which prevents us from
// exluding the subfolders we want to preserve.
// Also preserve GitVersion log files.
void SafeCleanDirectory(string directoryPath, bool deleteFiles)
{
	foreach (var directory in System.IO.Directory.EnumerateDirectories(directoryPath))
	{
		// Check if this folder is used for caching purposes
		if (directory.EndsWith("packages") || directory.EndsWith("analysis") || directory.EndsWith("archives"))
		{
			Information(" -> Skipping {0}", directory);
		}
		else
		{
			Information(" -> Cleaning {0}", directory);

			// Delete files in this folder
			if (deleteFiles) 
			{
				foreach (var file in System.IO.Directory.EnumerateFileSystemEntries(directory))
				{
					// Preserve GitVersion log files
					if (file != "gitversion.json.log" && file != "gitversion.buildserver.log")
					{
						DeleteFile(file);
					}
				}
			}

			// Clean the subfolders
			SafeCleanDirectory(directory, true);

			// Delete this folder if it's empty
			if (!System.IO.Directory.EnumerateFileSystemEntries(directory).Any())
			{
				System.IO.Directory.Delete(directory, false);
			}
		}
	}
}