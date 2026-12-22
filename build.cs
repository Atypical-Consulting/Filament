#:package Isotope.DotNet@0.5.0
// Filament's build (docs/adr/0039): `dotnet run build.cs -- <targets> [--options]`; no target lists them.
// Needs the .NET 11 SDK to run and the .NET 10 one beside it: the projects stay on net10.0, and
// playground/make-refpack.sh reads the net10.0 reference packs. Node must be on PATH too.
using System.Xml.Linq;
using Isotope;

return await new FilamentBuild(args).Run();

partial class FilamentBuild(string[] args) : IsotopeBuild(args)
{
    const string Solution = "Filament.sln";
    const string RuntimeDir = "src/filament-runtime";
    const string Packages = "artifacts/nuget"; // PackageOutputPath of the two packable projects
    static readonly string[] Packable = ["Filament.Sdk", "Filament.Templates"];

    // A slow runner misses vstest's default 90 s connection handshake.
    static readonly Dictionary<string, string?> TestEnvironment = new() { ["VSTEST_CONNECTION_TIMEOUT"] = "180" };

    string Configuration => Option("Release"); // --configuration
    bool Trx => Flag();                        // --trx: also write a .trx report per test project

    // NOT optional: the generator tests shell out to `node tools/canon.mjs`, which minifies through
    // `npx --no-install esbuild` resolved from the repo root. The version is pinned exactly because the
    // minified token stream IS what alpha-equivalence is computed over.
    [Target]
    Cmd RootTooling() => new("npm", "ci");

    // examples/FilamentApp copies dist/filament.js into its wwwroot at build time and dist/ is gitignored,
    // so the SOLUTION does not compile on a clean checkout until this has run.
    [Target]
    Cmd[] Runtime() => [new("npm", "ci", "--prefix", RuntimeDir), new("npm", "run", "build", "--prefix", RuntimeDir)];

    // The runtime is the one part the generator does NOT emit: its own suite is all that stands behind it.
    [Target, After(nameof(Runtime))]
    Cmd TestRuntime() => new("npm", "test", "--prefix", RuntimeDir);

    [Target]
    Cmd Restore() => DotNet.Restore(Solution);

    [Target, After(nameof(Restore), nameof(Runtime))]
    Cmd Compile() => DotNet.Build(Solution, Configuration, noRestore: true);

    // -m:1 runs the three test projects one at a time. On the Windows runner the generator suite takes
    // ~5 minutes (~30 s on macOS) because its gate tests shell out to node, and three testhosts competing
    // for that box made the analyzer host miss the handshake: "Test Run Aborted", with every test green.
    [Target, After(nameof(Compile), nameof(RootTooling))]
    Task<Step> Test(CancellationToken ct) => Run(DotNet.Test(Solution, Configuration, noBuild: true, extra:
        ["-m:1", .. Trx ? new[] { "--logger", "trx;LogFileName=test-results.trx" } : []]), ct);

    // THE EQUIVALENCE PROOF (decision 144): the FULL suite again, against the curated reference packs the
    // playground ships. It stops an SDK bump from silently growing the closure past playground/refpack.list.
    // It builds the solution itself, in the same obj/ folders, hence the RunsAfter.
    [Target, After(nameof(Runtime), nameof(RootTooling)), RunsAfter(nameof(Compile), nameof(Test), nameof(Pack))]
    Task<Step> ProveRefpack(CancellationToken ct) => Run(new("bash", "playground/prove-refpack.sh", "-m:1"), ct);

    // --- packages: `test prove-pack --version X.Y.Z` is the release gate ---

    // The tag IS the version: refuse to ship a package whose csproj disagrees with it.
    [Target]
    Step CheckVersion()
    {
        if (Require("version", out var version) is { } missing) return missing;
        foreach (var id in Packable)
        {
            var declared = PackageVersion(id);
            if (declared != version) return new CheckFailed($"{id} declares <Version>{declared}</Version>, not {version}");
        }
        return new Ok();
    }

    // Sdk publishes the generator for net8.0, a build Compile does not make, so no --no-build here.
    [Target, After(nameof(Compile)), RunsAfter(nameof(Test), nameof(CheckVersion))]
    Cmd[] Pack() => [.. Packable.Select(id => DotNet.Pack($"src/{id}", Configuration))];

    // The scaffold-from-pack loop, END TO END, on the very artifacts about to ship: install the template
    // FROM the .nupkg, scaffold outside the repo, resolve Filament.Sdk from the local feed, build.
    [Target, After(nameof(Pack))]
    async Task<Step> ProvePack(CancellationToken ct)
    {
        var feed = Path.GetFullPath(Packages);
        var work = Directory.CreateTempSubdirectory("filament-proof-").FullName;
        try
        {
            var app = Path.Combine(work, "ProofApp");
            // Its own template hive and package folder: neither the user's installed templates nor a
            // Filament.Sdk of the same version already in the global cache may take part in the proof.
            string[] hive = ["--debug:custom-hive", Path.Combine(work, "hive")];
            var scaffold = await Sh.Run(
            [
                new("dotnet", ["new", "install", Path.Combine(feed, $"Filament.Templates.{PackageVersion("Filament.Templates")}.nupkg"), .. hive]),
                new("dotnet", ["new", "filament", "-n", "ProofApp", "-o", app, .. hive]),
            ], ct);
            if (scaffold is not Ok) return scaffold;

            new XElement("configuration",
                new XElement("packageSources",
                    new XElement("add", new XAttribute("key", "filament-local"), new XAttribute("value", feed))))
                .Save(Path.Combine(app, "nuget.config"));
            var build = await Sh.Run("dotnet", ["build", app], ct,
                environment: new Dictionary<string, string?> { ["NUGET_PACKAGES"] = Path.Combine(work, "packages") });
            if (build is not Ok) return build;

            foreach (var file in new[] { "App.g.js", "filament.js" })
                if (!File.Exists(Path.Combine(app, "wwwroot", file))) return new CheckFailed($"the scaffolded app built without wwwroot/{file}");
            return new Ok();
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    // --- the playground engine (decision 144), staged into website/public ---

    // Needs the wasm-tools-net8 workload. RunsAfter: these write the generator's obj/ folder too.
    [Target, After(nameof(Runtime)), RunsAfter(nameof(Compile), nameof(Pack), nameof(ProveRefpack))]
    Cmd[] Playground() =>
    [
        new("bash", "playground/make-refpack.sh", "playground/Filament.Playground/wwwroot/refpack", "--manifest"),
        DotNet.Publish("playground/Filament.Playground", Configuration, output: "artifacts/playground"),
        new("bash", "playground/stage-engine.sh", "artifacts/playground/wwwroot", "website/public"),
    ];

    static Task<Step> Run(Cmd command, CancellationToken ct) =>
        Sh.Run(command.Tool, command.Args, ct, environment: TestEnvironment);

    static string PackageVersion(string id) =>
        XDocument.Load($"src/{id}/{id}.csproj").Descendants("Version").First().Value;
}
