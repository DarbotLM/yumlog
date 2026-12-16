namespace Yumlog.Native

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Yumlog.WidgetStudio.Domain
open Yumlog.WidgetStudio.Packaging
open Yumlog.WidgetStudio.Rendering
open Yumlog.WidgetStudio.Testing
open Yumlog.WidgetStudio.Validation

[<AbstractClass; Sealed>]
type private WidgetStudioCliCore =
    static let utf8NoBom = UTF8Encoding(false)

    static member RunAsync(args: string array) : Task<int> =
        task {
            if args.Length = 0 || WidgetStudioCliCore.HasFlag(args, "--help") || WidgetStudioCliCore.HasFlag(args, "-h") then
                WidgetStudioCliCore.PrintHelp()
                return 0
            else
                let command = args.[0].ToLowerInvariant()
                let rest = args |> Array.skip 1

                match command with
                | "validate" -> return WidgetStudioCliCore.Validate(rest)
                | "preview"
                | "open" -> return WidgetStudioCliCore.Preview(rest, (command = "open"))
                | "capabilities" -> return WidgetStudioCliCore.Capabilities(rest)
                | "package" -> return! WidgetStudioCliCore.PackageAsync(rest)
                | "self-test" -> return! WidgetStudioCliCore.SelfTestAsync(rest)
                | _ -> return WidgetStudioCliCore.Unknown(command)
        }

    static member private Validate(args: string array) =
        if args.Length = 0 then
            Console.Error.WriteLine("validate requires a manifest path.")
            1
        else
            let manifestPath = WidgetStudioCliCore.FullPath(args.[0])
            let project = WidgetStudioValidator.Load(manifestPath)
            let report = WidgetStudioValidator.Validate(project)

            if WidgetStudioCliCore.HasFlag(args, "--json") then
                Console.WriteLine(JsonSerializer.Serialize(report, WidgetStudioJson.Options))
            else
                WidgetStudioCliCore.PrintReport(manifestPath, report)

            if report.IsValid then 0 else 2

    static member private Preview(args: string array, launch: bool) =
        if args.Length = 0 then
            let command = if launch then "open" else "preview"
            Console.Error.WriteLine($"{command} requires a manifest path.")
            1
        else
            let manifestPath = WidgetStudioCliCore.FullPath(args.[0])
            let outputPath =
                if args.Length > 1 then WidgetStudioCliCore.FullPath(args.[1])
                elif launch then
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "DarbotLabs", "WidgetStudio", Path.GetFileNameWithoutExtension(manifestPath) + ".preview.html")
                else Path.ChangeExtension(manifestPath, ".preview.html")

            let project = WidgetStudioValidator.Load(manifestPath)
            let report = WidgetStudioValidator.Validate(project)
            if not report.IsValid then
                WidgetStudioCliCore.PrintReport(manifestPath, report)
                2
            elif String.Equals(manifestPath, outputPath, StringComparison.OrdinalIgnoreCase) then
                Console.Error.WriteLine("Choose a separate preview file to preserve the manifest.")
                1
            elif launch && not (outputPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || outputPath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) then
                Console.Error.WriteLine("open requires an .html or .htm preview file.")
                1
            else
                Directory.CreateDirectory(defaultArg (Path.GetDirectoryName(outputPath) |> Option.ofObj) (Directory.GetCurrentDirectory())) |> ignore
                File.WriteAllText(outputPath, WidgetPreviewRenderer.Render(project, report), utf8NoBom)
                if launch then
                    use _browser = Process.Start(ProcessStartInfo(outputPath, UseShellExecute = true))
                    Console.WriteLine($"Preview opened: {outputPath}")
                else
                    Console.WriteLine($"Preview written: {outputPath}")
                0

    static member private Capabilities(args: string array) =
        if args.Length = 0 then
            Console.Error.WriteLine("capabilities requires a manifest path.")
            1
        else
            let manifestPath = WidgetStudioCliCore.FullPath(args.[0])
            let project = WidgetStudioValidator.Load(manifestPath)
            let report = WidgetStudioValidator.Validate(project)
            let kindFilter = WidgetStudioCliCore.FlagValue(args, "--kind")

            let mutable index = WidgetCapabilityIndex.Create(project)

            match kindFilter with
            | Some kindFilter when not (String.IsNullOrWhiteSpace(kindFilter)) ->
                let filtered =
                    index.Capabilities
                    |> Array.filter (fun entry -> String.Equals(entry.Kind, kindFilter, StringComparison.OrdinalIgnoreCase))

                let counts =
                    filtered
                    |> Seq.groupBy (fun entry -> entry.Kind)
                    |> Seq.sortWith (fun (left, _) (right, _) ->
                        StringComparer.OrdinalIgnoreCase.Compare(left, right))
                    |> Seq.map (fun (kind, group) -> Collections.Generic.KeyValuePair<string, int>(kind, group |> Seq.length))
                    |> fun pairs -> Collections.Generic.Dictionary<string, int>(pairs, StringComparer.OrdinalIgnoreCase)

                index <- { index with Capabilities = filtered; CountsByKind = counts }
            | _ -> ()

            match WidgetStudioCliCore.FlagValue(args, "--out") with
            | Some outputPath when not (String.IsNullOrWhiteSpace(outputPath)) ->
                let resolved = WidgetStudioCliCore.FullPath(outputPath)
                Directory.CreateDirectory(defaultArg (Path.GetDirectoryName(resolved) |> Option.ofObj) (Directory.GetCurrentDirectory())) |> ignore
                File.WriteAllText(resolved, JsonSerializer.Serialize(index, WidgetStudioJson.Options), utf8NoBom)
                Console.WriteLine($"Capability index written: {resolved}")
            | _ -> ()

            if WidgetStudioCliCore.HasFlag(args, "--json") then
                Console.WriteLine(JsonSerializer.Serialize(index, WidgetStudioJson.Options))
            else
                Console.WriteLine($"Widget: {index.WidgetId} (schemaVersion {index.ProjectSchemaVersion}, contract major {index.SupportedContractMajor})")
                Console.WriteLine($"Capabilities: {index.Capabilities.Length}")

                for entry in index.Capabilities do
                    let permissions = if entry.Permissions.Length = 0 then "-" else String.Join("/", entry.Permissions)
                    let requires = if entry.Requires.Length = 0 then "-" else String.Join(",", entry.Requires)
                    Console.WriteLine($"  {entry.Kind,-14} {entry.Id,-34} v{entry.ContractVersion,-6} {entry.Transport,-12} {entry.Stability,-12} perms={permissions} activation={entry.Activation.Mode} requires={requires}")

            if report.IsValid then 0 else
                WidgetStudioCliCore.PrintReport(manifestPath, report)
                2

    static member private PackageAsync(args: string array) =
        task {
            if args.Length = 0 then
                Console.Error.WriteLine("package requires a manifest path.")
                return 1
            else
                let manifestPath = WidgetStudioCliCore.FullPath(args.[0])
                let packagePath =
                    WidgetStudioCliCore.FullPath(
                        if args.Length > 1 then args.[1] else Path.ChangeExtension(manifestPath, ".widget.zip"))

                let project = WidgetStudioValidator.Load(manifestPath)
                let report = WidgetStudioValidator.Validate(project)
                if not report.IsValid then
                    WidgetStudioCliCore.PrintReport(manifestPath, report)
                    return 2
                else
                    let schemaPaths: string array = WidgetStudioCliCore.ResolveSchemaPaths()
                    let! result = WidgetPackageExporter.ExportAsync(project, manifestPath, schemaPaths, packagePath, System.Threading.CancellationToken.None)
                    Console.WriteLine($"Package written: {result.PackagePath}")
                    let entries = String.Join(", ", result.Entries)
                    Console.WriteLine($"Entries: {entries}")
                    Console.WriteLine($"Bytes: {result.ByteLength}")
                    return 0
        }

    static member private SelfTestAsync(args: string array) =
        task {
            let artifactsDir =
                WidgetStudioCliCore.FullPath(
                    match WidgetStudioCliCore.FlagValue(args, "--work-dir") with
                    | None -> Path.Combine("dist", "widgetstudio-selftest")
                    | Some value -> value)

            let! result = WidgetStudioSelfTest.RunAsync(WidgetStudioCliCore.ResolveSamplesDirectory(), WidgetStudioCliCore.ResolveSchemasDirectory(), artifactsDir)

            for check in result.Checks do
                let mark = if check.Passed then "pass" else "FAIL"
                Console.WriteLine($"[{mark}] {check.Name}: {check.Detail}")

            for artifact in result.Artifacts do
                Console.WriteLine($"Self-test artifact: {artifact}")

            Console.WriteLine($"Self-test checks: {result.Checks.Length}, failed: {result.FailedCount}")
            return if result.Passed then 0 else 2
        }

    static member private PrintReport(manifestPath: string, report: WidgetValidationReport) =
        Console.WriteLine($"Validated: {manifestPath}")
        Console.WriteLine(if report.IsValid then "Status: valid" else "Status: invalid")

        for issue in report.Issues do
            Console.WriteLine($"[{issue.Severity}] {issue.Path} {issue.Code}: {issue.Message}")

    static member private ResolveSchemasDirectory() =
        [| Path.Combine(AppContext.BaseDirectory, "Schemas")
           Path.Combine(Directory.GetCurrentDirectory(), "apps", "Yumlog.Native", "Schemas") |]
        |> Array.find Directory.Exists

    static member private ResolveSamplesDirectory() =
        [| Path.Combine(AppContext.BaseDirectory, "Samples")
           Path.Combine(Directory.GetCurrentDirectory(), "apps", "Yumlog.Native", "Samples") |]
        |> Array.find Directory.Exists

    static member private ResolveSchemaPaths() =
        Directory.GetFiles(WidgetStudioCliCore.ResolveSchemasDirectory(), "*.json")
        |> Array.sortWith (fun left right ->
            StringComparer.Ordinal.Compare(Path.GetFileName(left), Path.GetFileName(right)))

    static member private FlagValue(args: string array, name: string) =
        let mutable value = None
        let mutable index = 0

        while index < args.Length - 1 && value.IsNone do
            if String.Equals(args.[index], name, StringComparison.OrdinalIgnoreCase) then
                value <- Some args.[index + 1]
            index <- index + 1

        value

    static member private HasFlag(args: seq<string>, flag: string) =
        args |> Seq.exists (fun arg -> String.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))

    static member private FullPath(path: string) =
        Path.GetFullPath(path, Directory.GetCurrentDirectory())

    static member private Unknown(command: string) =
        Console.Error.WriteLine($"Unknown command: {command}")
        WidgetStudioCliCore.PrintHelp()
        1

    static member private PrintHelp() =
        Console.WriteLine(
            """
Yumlog.WidgetStudio

Commands:
  validate <widget.json> [--json]
  preview <widget.json> [preview.html]
  open <widget.json> [preview.html]
  capabilities <widget.json> [--json] [--kind <kind>] [--out <index.json>]
  package <widget.json> [widget.widget.zip]
  self-test [--work-dir <path>]

The project schema models widget id, data sources, ACP actions, APIM operation bindings,
render schema, refresh cadence, preview generation, validation, and package export.

schemaVersion 1.0 is the frozen baseline. schemaVersion 1.1 adds the versioned capability
contract (tools, skills, workflows, connectors, plugins, extensions, MCP/API surfaces,
continuous AI loops) plus 'x-' namespaced vendor extension bags.
""")


module WidgetStudioCli =
    let runAsync (args: string array) =
        WidgetStudioCliCore.RunAsync(args)
