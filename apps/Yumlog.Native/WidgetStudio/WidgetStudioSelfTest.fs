namespace Yumlog.WidgetStudio.Testing

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Linq
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Yumlog.WidgetStudio.Domain
open Yumlog.WidgetStudio.Packaging
open Yumlog.WidgetStudio.Rendering
open Yumlog.WidgetStudio.Validation

[<CLIMutable>]
type SelfTestCheck =
    { Name: string
      Passed: bool
      Detail: string }

[<CLIMutable>]
type SelfTestResult =
    { Checks: SelfTestCheck array
      Artifacts: string array }
    with
        member this.Passed = this.Checks |> Array.forall (fun check -> check.Passed)
        member this.FailedCount = this.Checks |> Array.sumBy (fun check -> if check.Passed then 0 else 1)

[<AbstractClass; Sealed>]
type WidgetStudioSelfTest =
    static let baselineSample = "paperboy-livetile.widget.json"
    static let capabilitySample = "paperboy-capability-mesh.widget.json"
    static let utf8NoBom = UTF8Encoding(false)

    static member RunAsync(
        samplesDirectory: string,
        schemasDirectory: string,
        artifactsDirectory: string,
        ?cancellationToken: CancellationToken) =
        task {
            let token = defaultArg cancellationToken CancellationToken.None
            let checks = ResizeArray<SelfTestCheck>()
            let artifacts = ResizeArray<string>()
            Directory.CreateDirectory(artifactsDirectory) |> ignore

            let projectSchemaPath = Path.Combine(schemasDirectory, "widget-studio.project.schema.json")
            let capabilitySchemaPath = Path.Combine(schemasDirectory, "widget-studio.capability.schema.json")
            let schemaPaths =
                Directory.GetFiles(schemasDirectory, "*.json")
                |> Array.sortWith (fun left right ->
                    StringComparer.Ordinal.Compare(Path.GetFileName(left), Path.GetFileName(right)))

            WidgetStudioSelfTest.CheckSchemaFiles(projectSchemaPath, capabilitySchemaPath, checks)

            let baselineProject = WidgetStudioValidator.Load(Path.Combine(samplesDirectory, baselineSample))
            let baselineReport = WidgetStudioValidator.Validate(baselineProject)
            let capabilityProject = WidgetStudioValidator.Load(Path.Combine(samplesDirectory, capabilitySample))
            let capabilityReport = WidgetStudioValidator.Validate(capabilityProject)

            WidgetStudioSelfTest.Add(checks, "baseline.sample.version", String.Equals(baselineProject.SchemaVersion, WidgetStudioSchema.BaselineVersion, StringComparison.Ordinal), $"schemaVersion={baselineProject.SchemaVersion}")
            WidgetStudioSelfTest.Add(checks, "baseline.sample.valid", baselineReport.IsValid, WidgetStudioSelfTest.FormatErrors(baselineReport))
            WidgetStudioSelfTest.Add(
                checks,
                "baseline.sample.noCapabilityIssues",
                baselineReport.Issues
                |> Array.exists (fun issue ->
                    issue.Code.StartsWith("capability.", StringComparison.Ordinal)
                    || issue.Code.StartsWith("extensions.", StringComparison.Ordinal))
                |> not,
                "1.0 manifests must not gain capability or extension diagnostics")

            WidgetStudioSelfTest.Add(checks, "capability.sample.version", String.Equals(capabilityProject.SchemaVersion, WidgetStudioSchema.CapabilityVersion, StringComparison.Ordinal), $"schemaVersion={capabilityProject.SchemaVersion}")
            WidgetStudioSelfTest.Add(checks, "capability.sample.valid", capabilityReport.IsValid, WidgetStudioSelfTest.FormatErrors(capabilityReport))

            WidgetStudioSelfTest.CheckCapabilityIndex(capabilityProject, checks)
            WidgetStudioSelfTest.CheckVersionNegotiation(capabilityProject, checks)
            WidgetStudioSelfTest.CheckCapabilityDiagnostics(capabilityProject, checks)
            WidgetStudioSelfTest.CheckExtensionBag(capabilityProject, checks)
            WidgetStudioSelfTest.CheckIgniteFixture(samplesDirectory, checks)

            do! WidgetStudioSelfTest.CheckPackagesAsync(samplesDirectory, schemaPaths, artifactsDirectory, baselineProject, capabilityProject, checks, artifacts, token)

            WidgetStudioSelfTest.CheckPreviews(artifactsDirectory, baselineProject, baselineReport, capabilityProject, capabilityReport, checks, artifacts)

            return { Checks = checks.ToArray(); Artifacts = artifacts.ToArray() }
        }

    static member private CheckSchemaFiles(projectSchemaPath: string, capabilitySchemaPath: string, checks: ResizeArray<SelfTestCheck>) =
        use projectSchema = JsonDocument.Parse(File.ReadAllText(projectSchemaPath))
        let mutable id = Unchecked.defaultof<JsonElement>
        let projectId =
            if projectSchema.RootElement.TryGetProperty("$id", &id) then
                id.GetString()
            else
                null

        let projectIdDetail =
            match projectId with
            | null
            | "" -> "<missing>"
            | value -> value

        WidgetStudioSelfTest.Add(checks, "schema.project.id", String.Equals(projectId, WidgetStudioSchema.ProjectSchemaId, StringComparison.Ordinal), projectIdDetail)

        let declaredVersions =
            projectSchema.RootElement
                .GetProperty("properties")
                .GetProperty("schemaVersion")
                .GetProperty("enum")
                .EnumerateArray()
            |> Seq.choose (fun element -> element.GetString() |> Option.ofObj)
            |> Seq.toArray

        WidgetStudioSelfTest.Add(
            checks,
            "schema.project.versionEnum",
            WidgetStudioSchema.SupportedVersions |> Array.forall (fun version -> WidgetStudioSelfTest.ContainsOrdinal(declaredVersions, version)),
            String.Join(", ", declaredVersions))

        if not (File.Exists(capabilitySchemaPath)) then
            WidgetStudioSelfTest.Add(checks, "schema.capability.id", false, "capability schema file is missing")
        else
            use capabilitySchema = JsonDocument.Parse(File.ReadAllText(capabilitySchemaPath))
            let mutable capId = Unchecked.defaultof<JsonElement>
            let capabilityId =
                if capabilitySchema.RootElement.TryGetProperty("$id", &capId) then
                    capId.GetString()
                else
                    null

            let capabilityIdDetail =
                match capabilityId with
                | null
                | "" -> "<missing>"
                | value -> value

            WidgetStudioSelfTest.Add(checks, "schema.capability.id", String.Equals(capabilityId, WidgetCapabilityContract.ContractSchemaId, StringComparison.Ordinal), capabilityIdDetail)

    static member private CheckCapabilityIndex(capabilityProject: WidgetStudioProject, checks: ResizeArray<SelfTestCheck>) =
        let index = WidgetCapabilityIndex.Create(capabilityProject, DateTimeOffset.UnixEpoch)

        WidgetStudioSelfTest.Add(checks, "capabilityIndex.entries", index.Capabilities.Length = capabilityProject.Widget.Capabilities.Length, $"{index.Capabilities.Length} entries")

        let missingKinds =
            WidgetCapabilityContract.Kinds
            |> Seq.filter (fun kind -> not (index.CountsByKind.ContainsKey(kind)))
            |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
            |> Seq.toArray

        WidgetStudioSelfTest.Add(
            checks,
            "capabilityIndex.coversCoreKinds",
            missingKinds.Length = 0,
            if missingKinds.Length = 0 then "all core kinds present" else "missing: " + String.Join(", ", missingKinds))

        WidgetStudioSelfTest.Add(
            checks,
            "capabilityIndex.vendorFlag",
            index.Capabilities |> Array.exists (fun entry -> entry.VendorExtension),
            "at least one x- prefixed vendor capability is flagged")

        WidgetStudioSelfTest.Add(checks, "capabilityIndex.schemaUri", String.Equals(index.SchemaUri, WidgetCapabilityContract.IndexSchemaUri, StringComparison.Ordinal), index.SchemaUri)

        let json = JsonSerializer.Serialize(index, WidgetStudioJson.Options)
        WidgetStudioSelfTest.Add(checks, "capabilityIndex.serializable", json.Contains(@"""capabilities""", StringComparison.Ordinal), $"{json.Length} chars")

    static member private CheckVersionNegotiation(capabilityProject: WidgetStudioProject, checks: ResizeArray<SelfTestCheck>) =
        let downgraded = { capabilityProject with SchemaVersion = WidgetStudioSchema.BaselineVersion }
        let downgradedReport = WidgetStudioValidator.Validate(downgraded)
        WidgetStudioSelfTest.Add(checks, "version.capabilitiesGatedTo1_1", WidgetStudioSelfTest.HasCode(downgradedReport, "capability.schemaVersion.unsupported"), WidgetStudioSelfTest.FormatCodes(downgradedReport))

        let unknownVersion = { capabilityProject with SchemaVersion = "9.9" }
        WidgetStudioSelfTest.Add(checks, "version.unknownRejected", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(unknownVersion), "schemaVersion.unsupported"), "9.9 rejected")

        WidgetStudioSelfTest.Add(
            checks,
            "version.supportsCapabilities",
            WidgetStudioSchema.SupportsCapabilities("1.1") && not (WidgetStudioSchema.SupportsCapabilities("1.0")),
            "1.1 supports capabilities, 1.0 does not")

    static member private CheckCapabilityDiagnostics(capabilityProject: WidgetStudioProject, checks: ResizeArray<SelfTestCheck>) =
        let unknownKind = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with Kind = "notAKind" } |])
        WidgetStudioSelfTest.Add(checks, "capability.kind.unsupported", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(unknownKind), "capability.kind.unsupported"), "unknown kind is an error")

        let vendorKind = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with Kind = "x-darbot.observer" } |])
        let vendorReport = WidgetStudioValidator.Validate(vendorKind)
        WidgetStudioSelfTest.Add(checks, "capability.kind.vendorExtension", vendorReport.IsValid && WidgetStudioSelfTest.HasCode(vendorReport, "capability.kind.vendorExtension"), "x- kinds warn but stay valid")

        let futureContract = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with ContractVersion = "2.0" } |])
        WidgetStudioSelfTest.Add(checks, "capability.contractVersion.unsupported", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(futureContract), "capability.contractVersion.unsupported"), "major 2 rejected")

        let badContract = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with ContractVersion = "one" } |])
        WidgetStudioSelfTest.Add(checks, "capability.contractVersion.invalid", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(badContract), "capability.contractVersion.invalid"), "non numeric rejected")

        let missingRequirement = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with Requires = [| "cap.missing.thing" |] } |])
        WidgetStudioSelfTest.Add(checks, "capability.requires.missing", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(missingRequirement), "capability.requires.missing"), "unresolved requirement rejected")

        let cycle =
            WidgetStudioSelfTest.WithCapabilities(
                capabilityProject,
                [| { WidgetStudioSelfTest.BaseCapability() with Id = "cap.cycle.first"; Requires = [| "cap.cycle.second" |] }
                   { WidgetStudioSelfTest.BaseCapability() with Id = "cap.cycle.second"; Requires = [| "cap.cycle.first" |] } |])

        WidgetStudioSelfTest.Add(checks, "capability.requires.cycle", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(cycle), "capability.requires.cycle"), "requirement cycle rejected")

        let collision = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with Id = capabilityProject.Widget.DataSources.[0].Id } |])
        WidgetStudioSelfTest.Add(checks, "capability.id.collision", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(collision), "capability.id.collision"), "capability id may not shadow a data source id")

        let missingEntryPoint = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with Transport = "http"; EntryPoint = "" } |])
        WidgetStudioSelfTest.Add(checks, "capability.entryPoint.required", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(missingEntryPoint), "capability.entryPoint.required"), "remote transports need an entry point")

        let relativeEntryPoint = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with Transport = "http"; EntryPoint = "/relative/path" } |])
        WidgetStudioSelfTest.Add(checks, "capability.entryPoint.invalid", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(relativeEntryPoint), "capability.entryPoint.invalid"), "relative entry points rejected")

        let badPermission = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with Permissions = [| "superuser" |] } |])
        WidgetStudioSelfTest.Add(checks, "capability.permission.unsupported", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(badPermission), "capability.permission.unsupported"), "unknown permission rejected")

        let continuous =
            WidgetStudioSelfTest.WithCapabilities(
                capabilityProject,
                [| { WidgetStudioSelfTest.BaseCapability() with
                        Kind = "continuousAi"
                        Activation =
                            { Mode = "manual"
                              IntervalSeconds = 0
                              EventTopic = ""
                              Schedule = "" } } |])

        WidgetStudioSelfTest.Add(checks, "capability.continuousAi.activation", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(continuous), "capability.continuousAi.activation"), "continuous AI needs a live activation mode")

        let deprecated = WidgetStudioSelfTest.WithCapabilities(capabilityProject, [| { WidgetStudioSelfTest.BaseCapability() with Stability = "deprecated" } |])
        let deprecatedReport = WidgetStudioValidator.Validate(deprecated)
        WidgetStudioSelfTest.Add(
            checks,
            "capability.stability.deprecated",
            deprecatedReport.IsValid
            && WidgetStudioSelfTest.HasCode(deprecatedReport, "capability.stability.deprecated")
            && WidgetStudioSelfTest.HasCode(deprecatedReport, "capability.replacedBy.recommended"),
            "deprecation warns without blocking")

    static member private CheckExtensionBag(capabilityProject: WidgetStudioProject, checks: ResizeArray<SelfTestCheck>) =
        WidgetStudioSelfTest.Add(checks, "extensions.preserved", capabilityProject.Extensions.Count > 0, $"{capabilityProject.Extensions.Count} vendor extension keys")

        use invalidKeyDocument = JsonDocument.Parse("{}")
        let invalidKey =
            { capabilityProject with
                Extensions =
                    let dictionary = Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    dictionary.["notNamespaced"] <- invalidKeyDocument.RootElement.Clone()
                    dictionary }

        WidgetStudioSelfTest.Add(checks, "extensions.key.invalid", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(invalidKey), "extensions.key.invalid"), "extension keys must be x- namespaced")

        let downgraded = { capabilityProject with SchemaVersion = WidgetStudioSchema.BaselineVersion }
        WidgetStudioSelfTest.Add(checks, "extensions.gatedTo1_1", WidgetStudioSelfTest.HasCode(WidgetStudioValidator.Validate(downgraded), "extensions.schemaVersion.unsupported"), "extension bags require 1.1")

    static member private CheckPackagesAsync(
        samplesDirectory: string,
        schemaPaths: string array,
        artifactsDirectory: string,
        baselineProject: WidgetStudioProject,
        capabilityProject: WidgetStudioProject,
        checks: ResizeArray<SelfTestCheck>,
        artifacts: ResizeArray<string>,
        cancellationToken: CancellationToken) =
        task {
            let! baselinePackage =
                WidgetPackageExporter.ExportAsync(
                    baselineProject,
                    Path.Combine(samplesDirectory, baselineSample),
                    schemaPaths,
                    Path.Combine(artifactsDirectory, "paperboy.livetile.apim-symphony.widget.zip"),
                    cancellationToken)

            artifacts.Add(baselinePackage.PackagePath)

            let! capabilityPackage =
                WidgetPackageExporter.ExportAsync(
                    capabilityProject,
                    Path.Combine(samplesDirectory, capabilitySample),
                    schemaPaths,
                    Path.Combine(artifactsDirectory, "paperboy.livetile.capability-mesh.widget.zip"),
                    cancellationToken)

            artifacts.Add(capabilityPackage.PackagePath)

            let required =
                [| "widget.json"
                   "schemas/widget-studio.project.schema.json"
                   "preview/index.html"
                   "validation-report.json"
                   "package-manifest.json" |]

            WidgetStudioSelfTest.Add(checks, "package.baseline.entries", required |> Array.forall (fun entry -> WidgetStudioSelfTest.ContainsOrdinal(baselinePackage.Entries, entry)), String.Join(", ", baselinePackage.Entries))
            WidgetStudioSelfTest.Add(checks, "package.baseline.noCapabilityIndex", not (WidgetStudioSelfTest.ContainsOrdinal(baselinePackage.Entries, "capabilities/index.json")), "1.0 packages keep their original entry set")
            WidgetStudioSelfTest.Add(checks, "package.baseline.noCapabilitySchema", not (WidgetStudioSelfTest.ContainsOrdinal(baselinePackage.Entries, "schemas/widget-studio.capability.schema.json")), "1.0 packages do not ship the capability contract schema")

            WidgetStudioSelfTest.Add(checks, "package.capability.entries", required |> Array.forall (fun entry -> WidgetStudioSelfTest.ContainsOrdinal(capabilityPackage.Entries, entry)), String.Join(", ", capabilityPackage.Entries))
            WidgetStudioSelfTest.Add(checks, "package.capability.index", WidgetStudioSelfTest.ContainsOrdinal(capabilityPackage.Entries, "capabilities/index.json"), "capability packages publish capabilities/index.json")
            WidgetStudioSelfTest.Add(checks, "package.capability.contractSchema", WidgetStudioSelfTest.ContainsOrdinal(capabilityPackage.Entries, "schemas/widget-studio.capability.schema.json"), "capability contract schema ships with the package")
        }

    static member private CheckPreviews(
        artifactsDirectory: string,
        baselineProject: WidgetStudioProject,
        baselineReport: WidgetValidationReport,
        capabilityProject: WidgetStudioProject,
        capabilityReport: WidgetValidationReport,
        checks: ResizeArray<SelfTestCheck>,
        artifacts: ResizeArray<string>) =
        let baselinePreview = WidgetPreviewRenderer.Render(baselineProject, baselineReport)
        let baselinePreviewPath = Path.Combine(artifactsDirectory, "paperboy-livetile.preview.html")
        File.WriteAllText(baselinePreviewPath, baselinePreview, utf8NoBom)
        artifacts.Add(baselinePreviewPath)

        let capabilityPreview = WidgetPreviewRenderer.Render(capabilityProject, capabilityReport)
        let capabilityPreviewPath = Path.Combine(artifactsDirectory, "paperboy-capability-mesh.preview.html")
        File.WriteAllText(capabilityPreviewPath, capabilityPreview, utf8NoBom)
        artifacts.Add(capabilityPreviewPath)

        WidgetStudioSelfTest.Add(checks, "preview.baseline.noCapabilitySection",
            baselinePreview.Contains("data-capability-count=\"0\"", StringComparison.Ordinal),
            "1.0 previews expose no capability contracts")

        let capabilities = capabilityProject.Widget.Capabilities
        WidgetStudioSelfTest.Add(checks, "preview.capability.section",
            capabilities.Length > 0
            && capabilityPreview.Contains($"data-capability-count=\"{capabilities.Length}\"", StringComparison.Ordinal)
            && capabilityPreview.Contains(capabilities.[0].Id, StringComparison.Ordinal),
            "1.1 previews expose capability groups")

        let unsafeName = "</script><img src=x>"
        let escapedPreview = WidgetPreviewRenderer.Render({ baselineProject with Name = unsafeName }, baselineReport)
        WidgetStudioSelfTest.Add(checks, "preview.manifest.escaped",
            escapedPreview.Contains("id=\"widget-manifest\"", StringComparison.Ordinal)
            && escapedPreview.Contains("&lt;/script&gt;&lt;img src=x&gt;", StringComparison.Ordinal)
            && not (escapedPreview.Contains(unsafeName, StringComparison.Ordinal)),
            "Manifest values remain data in the workspace and JSON view")

    static member private WithCapabilities(project: WidgetStudioProject, capabilities: WidgetCapability array) =
        { project with
            Widget =
                { project.Widget with
                    Capabilities = capabilities } }

    static member private BaseCapability() =
        { Id = "cap.selftest.sample"
          Kind = "tool"
          DisplayName = "Self-test capability"
          Description = "Deterministic capability used by the Widget Studio self-test."
          ContractVersion = WidgetCapabilityContract.CurrentContractVersion
          Provider = "yumlog.widgetstudio"
          EntryPoint = "urn:yumlog:test:capability:v1"
          Transport = "inProcess"
          Stability = "stable"
          Permissions = [| "invoke" |]
          Requires = [||]
          InputSchemaUri = "urn:yumlog:test:capability:input:v1"
          OutputSchemaUri = "urn:yumlog:test:capability:output:v1"
          Tags = [||]
          ReplacedBy = ""
          Activation =
              { Mode = "manual"
                IntervalSeconds = 0
                EventTopic = ""
                Schedule = "" }
          Config = Nullable<JsonElement>() }

    static member private HasCode(report: WidgetValidationReport, code: string) =
        report.Issues |> Array.exists (fun issue -> String.Equals(issue.Code, code, StringComparison.Ordinal))

    static member private FormatErrors(report: WidgetValidationReport) =
        let errors =
            report.Issues
            |> Array.filter (fun issue -> String.Equals(issue.Severity, "error", StringComparison.OrdinalIgnoreCase))
            |> Array.map (fun issue -> $"{issue.Path} {issue.Code}")

        if errors.Length = 0 then "no errors" else String.Join("; ", errors)

    static member private FormatCodes(report: WidgetValidationReport) =
        report.Issues
        |> Array.map (fun issue -> issue.Code)
        |> Array.distinct
        |> String.concat ", "

    static member private CheckIgniteFixture(samplesDirectory: string, checks: ResizeArray<SelfTestCheck>) =
        let root = Path.Combine(samplesDirectory, "fixtures", "microsoft-ignite")
        let manifestPath = Path.Combine(root, "microsoft-ignite.widget.json")
        let zipPath = Path.Combine(root, "microsoft-ignite.widget.zip")

        try
            let project = WidgetStudioValidator.Load(manifestPath)
            let report = WidgetStudioValidator.Validate(project)
            WidgetStudioSelfTest.Add(checks, "fixture.ignite.version", String.Equals(project.SchemaVersion, WidgetStudioSchema.CapabilityVersion, StringComparison.Ordinal), $"schemaVersion={project.SchemaVersion}")
            WidgetStudioSelfTest.Add(checks, "fixture.ignite.valid", report.IsValid, WidgetStudioSelfTest.FormatErrors(report))

            let manifestBytes = File.ReadAllBytes(manifestPath)
            use document = JsonDocument.Parse(manifestBytes)
            let models = ResizeArray<string>()
            WidgetStudioSelfTest.CollectStrings(document.RootElement, "preferredModel", models)
            WidgetStudioSelfTest.Add(
                checks,
                "fixture.ignite.preferredModel",
                models |> Seq.exists (fun model -> String.Equals(model, "qwen3-0.6b", StringComparison.Ordinal)),
                if models.Count = 0 then "preferredModel not found" else "preferredModel=" + String.Join(",", models))

            use archive = ZipFile.OpenRead(zipPath)
            let mutable packagedMatches = false

            match archive.GetEntry("widget.json") with
            | null -> ()
            | widgetEntry ->
                use stream = widgetEntry.Open()
                use buffer = new MemoryStream()
                stream.CopyTo(buffer)
                packagedMatches <- buffer.ToArray().AsSpan().SequenceEqual(manifestBytes)

            let required = [| "widget.json"; "package-manifest.json"; "validation-report.json"; "preview/index.html" |]
            let missing = required |> Array.filter (fun name -> obj.ReferenceEquals(archive.GetEntry(name), null))
            WidgetStudioSelfTest.Add(
                checks,
                "fixture.ignite.package",
                packagedMatches && missing.Length = 0 && File.Exists(Path.Combine(root, "preview", "index.html")),
                if missing.Length = 0 then $"widget.json in package matches manifest={packagedMatches}" else "missing: " + String.Join(",", missing))
        with
        | :? IOException as error -> WidgetStudioSelfTest.Add(checks, "fixture.ignite.load", false, error.Message)
        | :? JsonException as error -> WidgetStudioSelfTest.Add(checks, "fixture.ignite.load", false, error.Message)
        | :? InvalidDataException as error -> WidgetStudioSelfTest.Add(checks, "fixture.ignite.load", false, error.Message)
        | :? UnauthorizedAccessException as error -> WidgetStudioSelfTest.Add(checks, "fixture.ignite.load", false, error.Message)

    static member private CollectStrings(element: JsonElement, propertyName: string, values: ResizeArray<string>) =
        match element.ValueKind with
        | JsonValueKind.Object ->
            for property in element.EnumerateObject() do
                if property.NameEquals(propertyName) && property.Value.ValueKind = JsonValueKind.String then
                    values.Add(defaultArg (property.Value.GetString() |> Option.ofObj) "")
                WidgetStudioSelfTest.CollectStrings(property.Value, propertyName, values)
        | JsonValueKind.Array ->
            for item in element.EnumerateArray() do
                WidgetStudioSelfTest.CollectStrings(item, propertyName, values)
        | _ -> ()

    static member private Add(checks: ResizeArray<SelfTestCheck>, name: string, passed: bool, detail: string) =
        checks.Add({ Name = name; Passed = passed; Detail = detail })

    static member private ContainsOrdinal(values: string array, expected: string) =
        values |> Array.exists (fun value -> String.Equals(value, expected, StringComparison.Ordinal))
