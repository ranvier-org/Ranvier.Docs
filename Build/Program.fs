module Docs.Build

open System
open System.IO
open System.Text.Json
open System.Security.Cryptography
open System.Threading
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

let rec findRoot (dir: DirectoryInfo) =
    if File.Exists(Path.Combine(dir.FullName, "Ranvier.Docs.slnx")) then
        dir.FullName
    elif isNull dir.Parent then
        failwith "Cannot locate Ranvier.Docs.slnx"
    else
        findRoot dir.Parent

let root = findRoot (DirectoryInfo AppContext.BaseDirectory)
let full path = Path.Combine(root, path)
let node args = Cmd.exec "node" args
let dotnet args = Cmd.exec "dotnet" args

let executeStage (definition: PlainStage) =
    let code =
        runCli [ "run" ] {
            cliName "docs-stage"
            env "RanvierTrace" "true"
            env "RANVIER_DOCS_ROOT" root
            env "CustomBeforeMicrosoftCommonTargets" (full "src/SourceDependencies.targets")
            env "MSBUILDDISABLENODEREUSE" "1"
            env "DOTNET_CLI_USE_MSBUILD_SERVER" "0"
            workdir root
            command "run" { definition }
        }

    if code <> 0 then
        failwith $"Documentation stage failed ({code})."

let hashFile path =
    File.ReadAllBytes path |> SHA256.HashData |> Convert.ToHexString

let current marker inputs =
    File.Exists(full marker)
    && File.ReadAllText(full marker) = (inputs |> List.map (full >> hashFile) |> String.concat ":")

let stamp marker inputs =
    Directory.CreateDirectory(Path.GetDirectoryName(full marker)) |> ignore
    File.WriteAllText(full marker, inputs |> List.map (full >> hashFile) |> String.concat ":")

let npm args =
    if OperatingSystem.IsWindows() then
        let cli =
            Environment.GetEnvironmentVariable("PATH").Split(Path.PathSeparator)
            |> Array.map (fun directory -> Path.Combine(directory.Trim('"'), "node_modules/npm/bin/npm-cli.js"))
            |> Array.tryFind File.Exists

        match cli with
        | Some cli -> node (cli :: args)
        | None ->
            failwith
                "Node 26 with its npm dependency manager is required. Install Node, then rerun the same docs command."
    else
        Cmd.exec "npm" args

let bootstrap =
    stage "restore documentation tooling" {
        workdir root

        stage "check Node compiler runtime" {
            node
                [
                    "--eval"
                    "if(Number(process.versions.node.split('.')[0])<26)throw Error('Documentation requires Node 26 or newer')"
                ]
        }

        stage "restore pinned browser dependencies" {
            proc {
                if
                    not (
                        [
                            "@playwright/test"
                            "animejs"
                            "parse5"
                            "pagefind"
                            "mdast-util-from-markdown"
                        ]
                        |> List.forall (fun package -> Directory.Exists(full ("node_modules/" + package)))
                    )
                    || not (current ".nacara/bootstrap/npm.lock" [ "package-lock.json" ])
                then
                    do! npm [ "ci"; "--no-audit"; "--no-fund" ] |> Proc.run

                stamp ".nacara/bootstrap/npm.lock" [ "package-lock.json" ]
            }
        }

        stage "restore pinned .NET tools" {
            proc {
                if not (current ".nacara/bootstrap/tools.lock" [ ".config/dotnet-tools.json"; "global.json" ]) then
                    do! dotnet [ "tool"; "restore" ] |> Proc.run

                stamp ".nacara/bootstrap/tools.lock" [ ".config/dotnet-tools.json"; "global.json" ]
            }
        }
    }

module Options =
    let source =
        Opt.strings "--source"
        |> Opt.description "Preview a local repository: --source view=../Ranvier.View (repeatable)"

    let local =
        Opt.flag "--local" |> Opt.description "Use the registered local checkouts"

    let registry =
        Opt.string "--registry"
        |> Opt.def "sources.json"
        |> Opt.description "Source registry path"

    let watch =
        Opt.flag "--watch"
        |> Opt.description "Serve and rebuild on source changes; never runs tests"

    let refresh =
        Opt.string "--refresh"
        |> Opt.def ""
        |> Opt.description "Accept updated source revisions: all, or comma-separated source ids"

    let suite =
        Opt.choices
            "--suite"
            ([ "node"; "examples"; "theme"; "metadata"; "browser" ]
             |> List.map (fun suite -> suite, suite))
        |> Opt.def "node"
        |> Opt.description "Run only the selected component's tests"

let sourceArguments sources local registry =
    [ "--registry"; registry ]
    @ (if local then [ "--local" ] else [])
    @ (sources |> List.collect (fun source -> [ "--source"; source ]))

let acquireWith arguments refresh =
    stage "acquire locked documentation sources" {
        workdir root

        node (
            [ "scripts/sources.mjs" ]
            @ arguments
            @ (if refresh = "" then []
               elif refresh = "all" then [ "--refresh" ]
               else [ "--refresh"; refresh ])
        )
    }

let acquire registry refresh =
    acquireWith [ "--registry"; registry ] refresh

let text (name: string) (element: JsonElement) : string = element.GetProperty(name).GetString()

let readPlan () =
    JsonDocument.Parse(File.ReadAllText(full ".nacara/build-plan.json"))

let buildPreparedAssets () =
    use plan = readPlan ()

    for bundle in plan.RootElement.GetProperty("bundles").EnumerateArray() do
        if not (bundle.GetProperty("cached").GetBoolean()) then
            let project = text "projectRoot" bundle

            let vars =
                bundle.GetProperty("env").EnumerateObject()
                |> Seq.map (fun property -> property.Name, property.Value.GetString())
                |> Seq.toList

            let buildConfig =
                match bundle.TryGetProperty("build") with
                | true, value when value.ValueKind = JsonValueKind.Object -> Some value
                | _ -> None

            let buildKind =
                buildConfig
                |> Option.bind (fun cfg ->
                    match cfg.TryGetProperty("kind") with
                    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                    | _ -> None)
                |> Option.defaultValue "fickl-vite"

            if buildKind = "npm" then
                let scriptName =
                    buildConfig
                    |> Option.bind (fun cfg ->
                        match cfg.TryGetProperty("script") with
                        | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                        | _ -> None)
                    |> Option.defaultValue "build"

                executeStage (
                    stage $"build browser example {Path.GetFileName(project)}" {
                        workdir project

                        for key, value in vars do
                            env key value

                        npm [ "ci"; "--no-audit"; "--no-fund" ]
                        npm [ "run"; scriptName ]
                    }
                )
            else
                let server =
                    buildConfig
                    |> Option.bind (fun cfg ->
                        match cfg.TryGetProperty("serverProject") with
                        | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                        | _ -> None)
                    |> Option.defaultWith (fun () ->
                        if Path.GetFileName(project) = "Ranvier.Motion" then
                            "Server/ServerChecks.fsproj"
                        else
                            "Server/Server.fsproj")

                let client =
                    buildConfig
                    |> Option.bind (fun cfg ->
                        match cfg.TryGetProperty("clientProject") with
                        | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                        | _ -> None)
                    |> Option.defaultValue "Client.fsproj"

                executeStage (
                    stage $"build browser example {Path.GetFileName(project)}" {
                        workdir project

                        for key, value in vars do
                            env key value

                        npm [ "ci"; "--no-audit"; "--no-fund" ]
                        dotnet [ "build"; server; "-c"; "Release"; "-m:1"; "-p:BuildInParallel=false" ]

                        dotnet
                            [
                                "run"
                                "--project"
                                server
                                "-c"
                                "Release"
                                "--no-build"
                                "--"
                                "--write-pages"
                            ]
                        // Run from this repository so its tool manifest supplies Fickl; the example's checkout carries a manifest of its own.
                        stage "compile the client with this repository's Fickl" {
                            workdir root

                            for key, value in vars do
                                env key value

                            dotnet
                                [
                                    "fickl"
                                    client
                                    "--cwd"
                                    project
                                    "--outDir"
                                    "generated"
                                    "--configuration"
                                    "Release"
                                ]
                        }

                        node [ Path.Combine(project, "node_modules/vite/bin/vite.js"); "build" ]
                    }
                )

    let performance = plan.RootElement.GetProperty("performance")

    if
        performance.ValueKind <> JsonValueKind.Null
        && not (performance.GetProperty("cached").GetBoolean())
    then
        executeStage (
            stage "generate recorded performance charts" {
                workdir (text "coreRoot" performance)

                node
                    [
                        text "generator" performance
                        text "runsDirectory" performance
                        text "outputFile" performance
                    ]
            }
        )

let prepare arguments =
    stage "prepare source content and runnable assets" {
        workdir root
        node ([ "scripts/prepare.mjs"; "plan" ] @ arguments)
        Proc.ofAsync (async { buildPreparedAssets () })
        node ([ "scripts/prepare.mjs"; "finish" ] @ arguments)
    }

let compile =
    stage "compile documentation host" {
        workdir root

        dotnet
            [
                "build"
                "src/Ranvier.Docs.Site/Ranvier.Docs.Site.fsproj"
                "-c"
                "Release"
                "-m:1"
                "--nologo"
            ]
    }

let render =
    stage "render shared documentation" {
        workdir root
        dotnet [ "src/Ranvier.Docs.Site/bin/Release/net10.0/Ranvier.Docs.Site.dll"; "build" ]
    }

let check =
    stage "validate published links, anchors and assets" {
        workdir root
        node [ "scripts/check-output.mjs" ]
    }

let serve =
    stage "serve documentation" {
        workdir root
        node [ "scripts/serve.mjs" ]
    }

let buildSolution =
    stage "compile verification projects" {
        workdir root

        dotnet
            [
                "build"
                "Ranvier.Docs.slnx"
                "-c"
                "Release"
                "-p:RanvierTrace=true"
                "--no-incremental"
                "-m:1"
                "--nologo"
            ]
    }

let installBrowser =
    stage "prepare browser verification runtime" {
        workdir root

        node (
            [ "node_modules/@playwright/test/cli.js"; "install" ]
            @ (if OperatingSystem.IsLinux() then [ "--with-deps" ] else [])
            @ [ "chromium" ]
        )
    }

let testSuite suite =
    let command () =
        match suite with
        | "node" ->
            node (
                [ "--test" ]
                @ ([ "tests"; "tests/site" ]
                   |> List.collect (fun directory -> Directory.GetFiles(full directory, "*.test.mjs") |> Array.toList))
            )
        | "examples" ->
            dotnet
                [
                    "run"
                    "--project"
                    "tests/examples/Ranvier.Docs.Maps.Tests.fsproj"
                    "-c"
                    "Release"
                    "--no-build"
                ]
        | "theme" ->
            dotnet
                [
                    "run"
                    "--project"
                    "tests/Nacara.Plugin.Ranvier.Tests/Nacara.Plugin.Ranvier.Tests.fsproj"
                    "-c"
                    "Release"
                    "--no-build"
                ]
        | "metadata" ->
            dotnet
                [
                    "run"
                    "--project"
                    "tests/examples/metadata/MetadataTests.fsproj"
                    "-c"
                    "Release"
                    "--no-build"
                ]
        | "browser" -> node [ "node_modules/@playwright/test/cli.js"; "test" ]
        | _ -> invalidArg "suite" suite

    stage $"test {suite}" {
        workdir root
        command ()
    }

let mutable rebuild = fun (_: string list) -> ()

let watchSources arguments =
    Proc.ofAsync (
        async {
            let! cancellation = Async.CancellationToken
            use changed = new AutoResetEvent(false)
            let mutable watchers: FileSystemWatcher list = []

            let ignored (path: string) =
                path.Replace('\\', '/').Split('/')
                |> Array.exists (fun segment ->
                    [
                        "bin"
                        "obj"
                        "node_modules"
                        "output"
                        "dist"
                        "generated"
                        "generated-tests"
                        ".nacara"
                        ".git"
                        ".generated"
                    ]
                    |> List.contains segment)

            let observe () =
                watchers |> List.iter _.Dispose()

                use metadata =
                    JsonDocument.Parse(File.ReadAllText(full ".generated/watch-roots.json"))

                let folders =
                    metadata.RootElement.EnumerateArray()
                    |> Seq.map _.GetString()
                    |> Seq.filter Directory.Exists
                    |> Seq.distinct
                    |> Seq.toList

                watchers <-
                    [
                        for folder in folders do
                            let watcher =
                                new FileSystemWatcher(folder, IncludeSubdirectories = (folder <> root))

                            let signal (event: FileSystemEventArgs) =
                                if not (ignored event.FullPath) then
                                    changed.Set() |> ignore

                            watcher.Changed.Add signal
                            watcher.Created.Add signal
                            watcher.Deleted.Add signal
                            watcher.Renamed.Add(fun event -> signal event)
                            watcher.Error.Add(fun _ -> changed.Set() |> ignore)
                            watcher.EnableRaisingEvents <- true
                            yield watcher
                    ]

            try
                observe ()

                while not cancellation.IsCancellationRequested do
                    let index = WaitHandle.WaitAny [| changed :> WaitHandle; cancellation.WaitHandle |]

                    if index = 0 then
                        do! Async.Sleep 300
                        changed.Reset() |> ignore

                        try
                            rebuild arguments
                            observe ()
                            Console.WriteLine "Documentation refreshed. Reload the browser to see changes."
                        with error ->
                            Console.Error.WriteLine
                                $"Preview rebuild failed: {error.Message}\nFix the source and save to retry."
            finally
                watchers |> List.iter _.Dispose()
        }
    )

let documentation =
    stage "documentation" {
        let! sources = Options.source
        and! local = Options.local
        and! registry = Options.registry
        and! watching = Options.watch
        let arguments = sourceArguments sources local registry
        bootstrap
        acquireWith arguments ""
        prepare arguments
        compile
        render
        check

        stage "preview" {
            when' watching
            parallel' 2
            serve
            stage "watch source repositories" { watchSources arguments }
        }
    }

[<EntryPoint>]
let main argv =
    rebuild <-
        fun arguments ->
            executeStage (
                stage "refresh documentation" {
                    prepare arguments
                    compile
                    render
                    check
                }
            )

    runCli argv {
        cliName "docs-build"
        env "RanvierTrace" "true"
        env "RANVIER_DOCS_ROOT" root
        env "CustomBeforeMicrosoftCommonTargets" (full "src/SourceDependencies.targets")
        env "MSBUILDDISABLENODEREUSE" "1"
        env "DOTNET_CLI_USE_MSBUILD_SERVER" "0"
        tui
        description "Ranvier documentation automation powered by Ranvier.Build"
        workdir root

        command "format" {
            stage "restore formatter" {
                workdir (full "Build")
                Cmd.exec "dotnet" [ "tool"; "restore" ]
            }

            Dotnet.Stages.fantomas
                {
                    Root = full "Build"
                    Paths = [ "." ]
                    BatchMaxChars = Dotnet.DefaultBatchMaxChars
                }
        }

        command "docs" {
            description "Build the docs, or preview them with --watch"
            documentation
        }

        command "prepare" {
            description "Restore and prepare registered documentation without rendering"

            stage "resolve inputs" {
                let! sources = Options.source
                and! local = Options.local
                and! registry = Options.registry
                let arguments = sourceArguments sources local registry

                stage "prepare documentation" {
                    bootstrap
                    acquireWith arguments ""
                    prepare arguments
                }
            }
        }

        command "sources" {
            description "Fetch locked sources or deliberately refresh selected revisions"
            bootstrap

            stage "resolve inputs" {
                let! registry = Options.registry
                and! refresh = Options.refresh
                acquire registry refresh
            }
        }

        command "check" {
            description "Validate generated links and assets"
            bootstrap
            check
        }

        command "validate-source" {
            description "Validate another repository's documentation manifest"
            stage "install validator dependencies" { npm [ "ci"; "--no-audit"; "--no-fund" ] }

            stage "validate repository documentation" {
                let! repository = Opt.string "--repo" |> Opt.def "."
                and! id = Opt.stringOption "--id"
                and! content = Opt.stringOption "--content"
                and! manifest = Opt.stringOption "--manifest"

                let optionalArgs =
                    [ "--id", id; "--content", content; "--manifest", manifest ]
                    |> List.collect (fun (key, value) ->
                        value |> Option.map (fun v -> [ key; v ]) |> Option.defaultValue [])

                node ([ "scripts/validate-repo.mjs"; "--repo"; repository ] @ optionalArgs)
            }
        }

        command "serve" {
            description "Serve an already built site"
            bootstrap
            serve
        }

        command "test" {
            description "Run a focused suite without rebuilding the whole site"
            bootstrap

            stage "resolve inputs" {
                let! suite = Options.suite

                stage "selected verification" {
                    stage "prepare missing source inputs" {
                        when' (suite <> "node" && not (File.Exists(full ".generated/DependencyRoots.props")))
                        acquire "sources.json" ""
                        prepare []
                    }

                    stage "prepare compiled test projects" {
                        when' ([ "examples"; "theme"; "metadata" ] |> List.contains suite)
                        buildSolution
                    }

                    stage "prepare missing browser output" {
                        when' (suite = "browser" && not (File.Exists(full "output/index.html")))
                        compile
                        render
                    }

                    stage "prepare browser tests" {
                        when' (suite = "browser")
                        installBrowser
                    }

                    testSuite suite
                }
            }
        }

        command "verify" {
            alias "ci"
            description "Run the full acceptance gate once, including browser setup"
            bootstrap
            testSuite "node"
            acquire "sources.json" ""
            prepare []
            compile
            render
            buildSolution
            testSuite "examples"
            testSuite "theme"
            testSuite "metadata"
            check
            installBrowser
            testSuite "browser"
        }

        command "publish" {
            description "Build, verify and deploy the published main revision through GitHub Actions"

            stage "publish central documentation" {
                Cmd.exec
                    "gh"
                    [
                        "workflow"
                        "run"
                        "docs.yml"
                        "--repo"
                        "ranvier-org/Ranvier.Docs.NET"
                        "--ref"
                        "main"
                        "-f"
                        "deploy=true"
                    ]
            }
        }
    }
