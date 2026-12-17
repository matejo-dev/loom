using System.Xml.Linq;

namespace Loom.Core.Tests;

/// <summary>
/// Enforces the dependency rule by reading the project files.
/// </summary>
public class ArchitectureTests
{
    private static readonly string[] ProjectRoots = ["src", "tests"];

    // The process wrapper and the Claude Code runner.
    private const string ProcessProject = "Loom.Cli";

    [Fact]
    public void Project_references_respect_the_dependency_rule()
    {
        var violations = new List<string>();

        foreach (var (project, references) in ReadProjectReferences())
        {
            foreach (var reference in references)
            {
                // Test projects may start the daemon in memory (WebApplicationFactory); nothing else may reference it.
                if (reference == "Loom.Host" && !project.EndsWith(".Tests", StringComparison.Ordinal))
                {
                    violations.Add($"{project} references Loom.Host, which only test projects may reference");
                }

                if (project == "Loom.Core" && reference.StartsWith("Loom.", StringComparison.Ordinal))
                {
                    violations.Add($"Loom.Core references {reference}, but Core references nothing of ours");
                }

                // The process wrapper and the Claude Code runner are shared by providers and adapters, so they reference
                // nothing of ours.
                if (project == ProcessProject && reference.StartsWith("Loom.", StringComparison.Ordinal))
                {
                    violations.Add($"{ProcessProject} references {reference}, but it references nothing of ours");
                }

                if (IsAdapter(project) && reference is not ("Loom.Core" or ProcessProject))
                {
                    violations.Add($"Adapter {project} references {reference}, but adapters reference only Loom.Core and {ProcessProject}");
                }

                // A provider builds on the provider layer's own part and on Core, never on another provider.
                if (IsProvider(project) && reference is not ("Loom.Llm" or "Loom.Core" or ProcessProject))
                {
                    violations.Add($"Provider {project} references {reference}, but providers reference only Loom.Llm, Loom.Core and {ProcessProject}");
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join('\n', violations));
    }

    // An image pasted with a line is read by no model and sent nowhere. No project
    // of the provider layer and no source or tracker adapter may name the image store: neither the namespace of the images
    // nor any of the image types (the rows, the files' port, an image's id). Read from the sources, every .cs file and the
    // project file (a global using) included, as the dependency rule is read from the project files.
    [Fact]
    public void No_provider_and_no_source_or_tracker_adapter_names_the_image_store()
    {
        string[] names =
        [
            typeof(Loom.Core.Images.StepImage).Namespace!,
            nameof(Loom.Core.Storage.IImageFiles),
            nameof(Loom.Core.Storage.IStepImageRepository),
            nameof(Loom.Core.Images.StepImage),
            nameof(Loom.Core.Images.PastedImage),
            nameof(Loom.Core.Images.ImageContent),
            nameof(ImageId),
        ];
        var root = FindRepoRoot();
        var projects = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => ReachesOutside(Path.GetFileNameWithoutExtension(p)))
            .ToList();
        var violations = new List<string>();

        foreach (var project in projects)
        {
            var folder = Path.GetDirectoryName(project)!;
            var files = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
                .Where(f => !IsBuildOutput(Path.GetRelativePath(folder, f)))
                .Append(project);
            foreach (var file in files)
            {
                var text = File.ReadAllText(file, System.Text.Encoding.UTF8);
                violations.AddRange(names
                    .Where(n => text.Contains(n, StringComparison.Ordinal))
                    .Select(n => $"{Path.GetRelativePath(root, file)} names {n}"));
            }
        }

        Assert.Contains(projects, p => Path.GetFileNameWithoutExtension(p) == "Loom.Llm");
        Assert.Contains(projects, p => Path.GetFileNameWithoutExtension(p) == "Loom.Sources.Ado");
        Assert.True(violations.Count == 0, string.Join('\n', violations));
    }

    [Fact]
    public void Every_project_file_is_found()
    {
        var projects = ReadProjectReferences().Select(p => p.Project).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("Loom.Core", projects);
        Assert.Contains("Loom.Host", projects);
        Assert.Contains(ProcessProject, projects);
    }

    private static bool IsAdapter(string project) =>
        project.StartsWith("Loom.Store.", StringComparison.Ordinal)
        || project.StartsWith("Loom.Sources.", StringComparison.Ordinal)
        || project == "Loom.Llm";

    private static bool IsProvider(string project) => project.StartsWith("Loom.Llm.", StringComparison.Ordinal);

    // The provider layer (Loom.Llm and every provider) and the source and tracker adapters (Loom.Sources.*): what reads or
    // sends text outside loom.
    private static bool ReachesOutside(string project) =>
        project == "Loom.Llm" || IsProvider(project) || project.StartsWith("Loom.Sources.", StringComparison.Ordinal);

    // A file under the project's bin or obj folder, on either separator.
    private static bool IsBuildOutput(string relative)
    {
        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return first is "bin" or "obj";
    }

    private static IEnumerable<(string Project, string[] References)> ReadProjectReferences()
    {
        var root = FindRepoRoot();

        foreach (var folder in ProjectRoots)
        {
            foreach (var csproj in Directory.EnumerateFiles(Path.Combine(root, folder), "*.csproj", SearchOption.AllDirectories))
            {
                var references = XDocument.Load(csproj)
                    .Descendants("ProjectReference")
                    .Select(e => (string?)e.Attribute("Include"))
                    .OfType<string>()
                    .Select(ProjectNameOf)
                    .ToArray();

                yield return (Path.GetFileNameWithoutExtension(csproj), references);
            }
        }
    }

    // Include paths may use either separator, whichever OS wrote the file.
    private static string ProjectNameOf(string include)
    {
        var normalized = include.Replace('\\', '/');
        var fileName = normalized[(normalized.LastIndexOf('/') + 1)..];
        return Path.GetFileNameWithoutExtension(fileName);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Loom.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Loom.slnx not found above " + AppContext.BaseDirectory);
    }
}
