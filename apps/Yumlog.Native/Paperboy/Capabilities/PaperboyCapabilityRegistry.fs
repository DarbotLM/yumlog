namespace Paperboy.Desktop.Capabilities

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open System.Text.RegularExpressions
open Paperboy.Desktop.Cards

[<Sealed>]
type PaperboyCapabilityRegistry() =
    static let readOptions =
        JsonSerializerOptions(
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        )

    static let writeOptions =
        JsonSerializerOptions(
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        )

    static let idPattern = Regex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)
    static let shared = PaperboyCapabilityRegistry()

    let gate = obj ()
    let mutable index = Unchecked.defaultof<PaperboyCapabilityIndex>

    static member ManifestSearchPattern = "*.extension.json"
    static member AppRootRelativePath = @"Assets\Extensions"
    static member Shared = shared

    member this.Index
        with get () =
            lock gate (fun () ->
                if isNull (box index) then
                    index <- PaperboyCapabilityRegistry.Build(PaperboyCapabilityRegistry.DefaultRoots())

                index)

    member this.Refresh() =
        let refreshed = PaperboyCapabilityRegistry.Build(PaperboyCapabilityRegistry.DefaultRoots())

        lock gate (fun () ->
            index <- refreshed
        )

        refreshed

    member this.IndexJson() =
        JsonSerializer.Serialize(this.Index, writeOptions)

    member this.ExtensionsJson() =
        JsonSerializer.Serialize(
            {| SchemaVersion = this.Index.SchemaVersion
               Schema = this.Index.Schema
               GeneratedAtUtc = this.Index.GeneratedAtUtc
               Roots = this.Index.Roots
               Policy = this.Index.Policy
               Extensions = this.Index.Extensions
               Diagnostics = this.Index.Diagnostics |},
            writeOptions
        )

    static member Serialize<'T>(value: 'T) =
        JsonSerializer.Serialize(value, writeOptions)

    member this.FindExtension(id: string) : PaperboyExtensionSummary | null =
        this.Index.Extensions
        |> Array.tryFind (fun extensionSummary -> String.Equals(extensionSummary.Id, id, StringComparison.OrdinalIgnoreCase))
        |> Option.toObj

    member this.FindCapability(id: string) : PaperboyCapabilityEntry | null =
        this.Index.Capabilities
        |> Array.tryFind (fun capability -> String.Equals(capability.Id, id, StringComparison.OrdinalIgnoreCase))
        |> Option.toObj

    member this.Query(kind: string | null, tag: string | null, includeBuiltIn: bool) =
        this.Index.Capabilities
        |> Array.filter (fun capability ->
            includeBuiltIn
            || not (String.Equals(capability.Source, PaperboyCapabilityTransports.BuiltIn, StringComparison.OrdinalIgnoreCase)))
        |> Array.filter (fun capability ->
            String.IsNullOrWhiteSpace(kind)
            || String.Equals(capability.Kind, kind, StringComparison.OrdinalIgnoreCase))
        |> Array.filter (fun capability ->
            String.IsNullOrWhiteSpace(tag)
            || capability.Tags |> Array.exists (fun value -> String.Equals(value, tag, StringComparison.OrdinalIgnoreCase)))
        :> IReadOnlyList<_>

    static member DefaultRoots() =
        let roots = ResizeArray<string>()
        roots.Add(Path.Combine(AppContext.BaseDirectory, "Assets", "Extensions"))
        roots.Add(Path.Combine(AppContext.BaseDirectory, "extensions"))

        PaperboyCapabilityRegistry.AddProfileRoot(roots, Environment.SpecialFolder.CommonApplicationData)
        PaperboyCapabilityRegistry.AddProfileRoot(roots, Environment.SpecialFolder.ApplicationData)

        let userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)

        if not (String.IsNullOrWhiteSpace(userProfile)) then
            roots.Add(Path.Combine(userProfile, ".paperboy", "extensions"))

        match Environment.GetEnvironmentVariable(PaperboyCapabilityEnvironment.RootsVariable) with
        | null -> ()
        | configured when String.IsNullOrWhiteSpace(configured) -> ()
        | configured ->
            for entry in configured.Split([| Path.PathSeparator; ';' |], StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) do
                roots.Add(entry)

        roots
        |> Seq.map PaperboyCapabilityRegistry.NormalizeRoot
        |> Seq.filter (fun root -> not (String.IsNullOrWhiteSpace(root)))
        |> Seq.distinctBy (fun root -> root.ToUpperInvariant())
        |> Seq.toArray
        :> IReadOnlyList<_>

    static member ExternalInvocationAllowed() =
        let value = Environment.GetEnvironmentVariable(PaperboyCapabilityEnvironment.AllowInvokeVariable)

        String.Equals(value, "1", StringComparison.Ordinal)
        || String.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
        || String.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)

    static member Build(roots: IReadOnlyList<string>) : PaperboyCapabilityIndex =
        let allowExternal = PaperboyCapabilityRegistry.ExternalInvocationAllowed()
        let diagnostics = ResizeArray<PaperboyCapabilityDiagnostic>()
        let extensions = ResizeArray<PaperboyExtensionSummary>()
        let builtInCapabilities: PaperboyCapabilityEntry array =
            PaperboyCapabilityRegistry.BuiltInCapabilities() |> Seq.toArray

        let capabilities = ResizeArray<PaperboyCapabilityEntry>(builtInCapabilities)
        let extensionCards = ResizeArray<AgentCardDefinition>()
        let seenExtensionIds = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let seenCapabilityIds = HashSet<string>(capabilities |> Seq.map (fun capability -> capability.Id), StringComparer.OrdinalIgnoreCase)

        let appRoots =
            HashSet<string>(
                [|
                    PaperboyCapabilityRegistry.NormalizeRoot(Path.Combine(AppContext.BaseDirectory, "Assets", "Extensions"))
                    PaperboyCapabilityRegistry.NormalizeRoot(Path.Combine(AppContext.BaseDirectory, "extensions"))
                |],
                StringComparer.OrdinalIgnoreCase
            )

        for root in roots do
            if Directory.Exists(root) then
                let trust =
                    if appRoots.Contains(root) then PaperboyExtensionTrust.App else PaperboyExtensionTrust.External

                for manifestPath in PaperboyCapabilityRegistry.EnumerateManifests(root, diagnostics) do
                    match PaperboyCapabilityRegistry.ReadManifest(manifestPath, diagnostics) with
                    | None -> ()
                    | Some (manifest: PaperboyExtensionManifest) ->
                        if not (seenExtensionIds.Add(manifest.Id)) then
                            diagnostics.Add(
                                { Path = manifestPath
                                  Severity = "warning"
                                  Message = $"Duplicate extension id '{manifest.Id}' ignored; the first discovered manifest wins." }
                            )
                        else
                            let invocationAllowed =
                                manifest.Enabled
                                && (trust = PaperboyExtensionTrust.App || allowExternal)

                            let manifestDirectory =
                                match Path.GetDirectoryName(manifestPath) with
                                | null -> root
                                | value -> value

                            let accepted = ResizeArray<PaperboyCapabilityDescriptor>()

                            for descriptor: PaperboyCapabilityDescriptor in manifest.Capabilities do
                                if PaperboyCapabilityRegistry.ValidateCapability(manifest, descriptor, manifestPath, diagnostics) then
                                    if not (seenCapabilityIds.Add(descriptor.Id)) then
                                        diagnostics.Add(
                                            { Path = manifestPath
                                              Severity = "warning"
                                              Message = $"Capability id '{descriptor.Id}' is already registered; skipped." }
                                        )
                                    else
                                        accepted.Add(descriptor)
                                        capabilities.Add(
                                            PaperboyCapabilityRegistry.ToEntry(manifest, descriptor, manifestDirectory, trust, invocationAllowed)
                                        )

                            for card: AgentCardDefinition in manifest.Cards do
                                if not (isNull (box card)) && not (String.IsNullOrWhiteSpace(card.Id)) then
                                    extensionCards.Add(PaperboyCapabilityRegistry.NormalizeCard(card))

                            let summary: PaperboyExtensionSummary =
                                { Id = manifest.Id
                                  Name = if String.IsNullOrWhiteSpace(manifest.Name) then manifest.Id else manifest.Name
                                  Version = manifest.Version
                                  Kind = manifest.Kind
                                  Publisher = manifest.Publisher
                                  Description = manifest.Description
                                  Enabled = manifest.Enabled
                                  Trust = trust
                                  InvocationAllowed = invocationAllowed
                                  ManifestPath = manifestPath
                                  Root = root
                                  Tags = manifest.Tags
                                  CapabilityIds = accepted |> Seq.map (fun descriptor -> descriptor.Id) |> Seq.toArray
                                  CardIds =
                                    manifest.Cards
                                    |> Array.filter (fun card -> not (isNull (box card)))
                                    |> Array.map (fun card -> card.Id)
                                  Resources = manifest.Resources
                                  Requires = manifest.Requires }

                            extensions.Add(summary)

        let policy: PaperboyCapabilityPolicy =
            { AllowExternalInvocation = allowExternal
              AllowExternalInvocationVariable = PaperboyCapabilityEnvironment.AllowInvokeVariable
              RootsVariable = PaperboyCapabilityEnvironment.RootsVariable
              Notes =
                  if allowExternal then
                      $"External capability invocation is enabled by {PaperboyCapabilityEnvironment.AllowInvokeVariable}."
                  else
                      $"Only app-trusted extensions under '{PaperboyCapabilityRegistry.AppRootRelativePath}' may be invoked. Set {PaperboyCapabilityEnvironment.AllowInvokeVariable}=1 to allow user/machine roots." }

        let result: PaperboyCapabilityIndex =
            { SchemaVersion = PaperboyExtensionManifest.CurrentSchemaVersion
              Schema = PaperboyExtensionManifest.SchemaUri
              GeneratedAtUtc = DateTimeOffset.UtcNow
              Roots = roots |> Seq.toArray
              Policy = policy
              Extensions = extensions.ToArray()
              Capabilities = capabilities.ToArray()
              ExtensionCards = extensionCards.ToArray()
              Diagnostics = diagnostics.ToArray() }

        result

    static member BuiltInCapabilities() : IReadOnlyList<PaperboyCapabilityEntry> =
        PaperboyBuiltInToolSource.Descriptors
        |> Seq.map (fun tool ->
            let entry: PaperboyCapabilityEntry =
                { Id = tool.Name
                  Kind = PaperboyCapabilityKinds.Tool
                  Title = tool.Name
                  Description = tool.Description
                  Transport = PaperboyCapabilityTransports.BuiltIn
                  Source = PaperboyCapabilityTransports.BuiltIn
                  ExtensionId = "paperboy"
                  Trust = PaperboyExtensionTrust.App
                  Invocable = true
                  InvocationNote = "Call through MCP tools/call."
                  Tags = [| "paperboy"; "mcp" |]
                  Cards = [| "paperboy.mcp" |]
                  Descriptor = null
                  ManifestDirectory = "" }

            entry)
        |> Seq.toArray
        :> IReadOnlyList<_>

    static member private ToEntry(
        manifest: PaperboyExtensionManifest,
        descriptor: PaperboyCapabilityDescriptor,
        manifestDirectory: string,
        trust: string,
        invocationAllowed: bool
    ) : PaperboyCapabilityEntry =
        let transportInvocable = PaperboyCapabilityTransports.IsInvocable(descriptor.Transport)
        let invocable = transportInvocable && invocationAllowed

        let note =
            if not manifest.Enabled then
                "Extension manifest sets enabled=false."
            elif not transportInvocable then
                $"Transport '{descriptor.Transport}' is descriptive only; Paperboy publishes the contract without executing it."
            elif invocable then
                "Invoke through paperboy.extensions.invoke."
            else
                $"External extension invocation is blocked. Set {PaperboyCapabilityEnvironment.AllowInvokeVariable}=1 to allow it."

        { Id = descriptor.Id
          Kind = if String.IsNullOrWhiteSpace(descriptor.Kind) then PaperboyCapabilityKinds.Tool else descriptor.Kind
          Title = if String.IsNullOrWhiteSpace(descriptor.Title) then descriptor.Id else descriptor.Title
          Description = descriptor.Description
          Transport = descriptor.Transport
          Source = manifest.Id
          ExtensionId = manifest.Id
          Trust = trust
          Invocable = invocable
          InvocationNote = note
          Tags = descriptor.Tags
          Cards = descriptor.Cards
          Descriptor = descriptor
          ManifestDirectory = manifestDirectory }

    static member private EnumerateManifests(root: string, diagnostics: ResizeArray<PaperboyCapabilityDiagnostic>) =
        try
            Directory.EnumerateFiles(
                root,
                PaperboyCapabilityRegistry.ManifestSearchPattern,
                EnumerationOptions(
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 4,
                    IgnoreInaccessible = true,
                    MatchCasing = MatchCasing.CaseInsensitive
                )
            )
            |> Seq.sort
            |> Seq.filter (fun path -> not (Path.GetFileName(path).EndsWith(".schema.json", StringComparison.OrdinalIgnoreCase)))
            |> Seq.toArray
        with
        | :? IOException as ex ->
            diagnostics.Add({ Path = root; Severity = "error"; Message = $"Could not enumerate extension root: {ex.Message}" })
            Array.empty
        | :? UnauthorizedAccessException as ex ->
            diagnostics.Add({ Path = root; Severity = "error"; Message = $"Could not enumerate extension root: {ex.Message}" })
            Array.empty

    static member private ReadManifest(
        manifestPath: string,
        diagnostics: ResizeArray<PaperboyCapabilityDiagnostic>
    ) : PaperboyExtensionManifest option =
        try
            match JsonSerializer.Deserialize<PaperboyExtensionManifest>(File.ReadAllText(manifestPath), readOptions) with
            | null ->
                diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = "Manifest deserialized to null." })
                None
            | deserialized ->
                let manifest = PaperboyCapabilityRegistry.Normalize(deserialized)

                if String.IsNullOrWhiteSpace(manifest.Id) || not (idPattern.IsMatch(manifest.Id)) then
                    diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = "Manifest 'id' is required and must match ^[A-Za-z0-9][A-Za-z0-9._-]*$." })
                    None
                else
                    let mutable major = 0

                    if not (PaperboyCapabilityRegistry.TryGetMajorVersion(manifest.SchemaVersion, &major)) then
                        diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = $"Manifest 'schemaVersion' '{manifest.SchemaVersion}' is not a recognized version." })
                        None
                    else
                        if major > 1 then
                            diagnostics.Add({ Path = manifestPath; Severity = "warning"; Message = $"Manifest 'schemaVersion' {manifest.SchemaVersion} is newer than the supported {PaperboyExtensionManifest.CurrentSchemaVersion} contract; unknown fields are ignored." })

                        if not (PaperboyExtensionKinds.Known |> Array.exists (fun kind -> String.Equals(kind, manifest.Kind, StringComparison.OrdinalIgnoreCase))) then
                            diagnostics.Add({ Path = manifestPath; Severity = "warning"; Message = $"Unknown extension kind '{manifest.Kind}'; the manifest still loads." })

                        Some manifest
        with
        | :? JsonException as ex ->
            diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = $"Manifest could not be read: {ex.Message}" })
            None
        | :? IOException as ex ->
            diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = $"Manifest could not be read: {ex.Message}" })
            None
        | :? UnauthorizedAccessException as ex ->
            diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = $"Manifest could not be read: {ex.Message}" })
            None

    static member private Normalize(manifest: PaperboyExtensionManifest) : PaperboyExtensionManifest =
        let id =
            if isNull (box manifest.Id) then "" else manifest.Id

        let normalized: PaperboyExtensionManifest =
            { manifest with
                SchemaVersion =
                    if String.IsNullOrWhiteSpace(manifest.SchemaVersion) then
                        PaperboyExtensionManifest.CurrentSchemaVersion
                    else
                        manifest.SchemaVersion.Trim()
                Id = id.Trim()
                Kind =
                    if String.IsNullOrWhiteSpace(manifest.Kind) then
                        PaperboyExtensionKinds.Extension
                    else
                        manifest.Kind.Trim()
                Version =
                    if String.IsNullOrWhiteSpace(manifest.Version) then
                        "0.0.0"
                    else
                        manifest.Version.Trim()
                Tags = if isNull (box manifest.Tags) then Array.empty else manifest.Tags
                Capabilities =
                    (if isNull (box manifest.Capabilities) then Array.empty else manifest.Capabilities)
                    |> Array.filter (fun capability -> not (isNull (box capability)))
                    |> Array.map PaperboyCapabilityRegistry.NormalizeCapability
                Cards =
                    (if isNull (box manifest.Cards) then Array.empty else manifest.Cards)
                    |> Array.filter (fun card -> not (isNull (box card)))
                Resources = if isNull (box manifest.Resources) then Array.empty else manifest.Resources }

        normalized

    static member private NormalizeCapability(
        descriptor: PaperboyCapabilityDescriptor
    ) : PaperboyCapabilityDescriptor =
        let id =
            if isNull (box descriptor.Id) then "" else descriptor.Id

        let normalized: PaperboyCapabilityDescriptor =
            { descriptor with
                Id = id.Trim()
                Kind =
                    if String.IsNullOrWhiteSpace(descriptor.Kind) then
                        PaperboyCapabilityKinds.Tool
                    else
                        descriptor.Kind.Trim()
                Transport =
                    if String.IsNullOrWhiteSpace(descriptor.Transport) then
                        PaperboyCapabilityTransports.Manual
                    else
                        descriptor.Transport.Trim().ToLowerInvariant()
                Args = if isNull (box descriptor.Args) then Array.empty else descriptor.Args
                Headers = if isNull (box descriptor.Headers) then Dictionary<string, string>() else descriptor.Headers
                Tags = if isNull (box descriptor.Tags) then Array.empty else descriptor.Tags
                Cards = if isNull (box descriptor.Cards) then Array.empty else descriptor.Cards
                TimeoutSeconds = if descriptor.TimeoutSeconds > 0 && descriptor.TimeoutSeconds <= 900 then descriptor.TimeoutSeconds else 60 }

        normalized

    static member private NormalizeCard(card: AgentCardDefinition) : AgentCardDefinition =
        let normalized: AgentCardDefinition =
            { card with
                Inputs = if isNull (box card.Inputs) then Array.empty else card.Inputs
                Outputs = if isNull (box card.Outputs) then Array.empty else card.Outputs
                Actions = if isNull (box card.Actions) then Array.empty else card.Actions
                LiveTileState = PaperboyCapabilityRegistry.NonNullString(card.LiveTileState) }

        normalized

    static member private ValidateCapability(
        manifest: PaperboyExtensionManifest,
        descriptor: PaperboyCapabilityDescriptor,
        manifestPath: string,
        diagnostics: ResizeArray<PaperboyCapabilityDiagnostic>
    ) =
        if String.IsNullOrWhiteSpace(descriptor.Id) || not (idPattern.IsMatch(descriptor.Id)) then
            diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = $"Extension '{manifest.Id}' declares a capability without a valid 'id'." })
            false
        elif not (PaperboyCapabilityTransports.Known |> Array.exists (fun transport -> String.Equals(transport, descriptor.Transport, StringComparison.OrdinalIgnoreCase))) then
            diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = $"Capability '{descriptor.Id}' uses unsupported transport '{descriptor.Transport}'." })
            false
        elif String.Equals(descriptor.Transport, PaperboyCapabilityTransports.BuiltIn, StringComparison.OrdinalIgnoreCase) then
            diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = $"Capability '{descriptor.Id}' may not claim the reserved 'builtin' transport." })
            false
        elif String.Equals(descriptor.Transport, PaperboyCapabilityTransports.Process, StringComparison.OrdinalIgnoreCase)
             && String.IsNullOrWhiteSpace(descriptor.Command) then
            diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = $"Capability '{descriptor.Id}' uses the process transport without a 'command'." })
            false
        elif String.Equals(descriptor.Transport, PaperboyCapabilityTransports.Http, StringComparison.OrdinalIgnoreCase)
             && (let mutable uri = Unchecked.defaultof<Uri>
                 not (Uri.TryCreate(descriptor.Url, UriKind.Absolute, &uri))) then
            diagnostics.Add({ Path = manifestPath; Severity = "error"; Message = $"Capability '{descriptor.Id}' uses the http transport without an absolute 'url'." })
            false
        else
            if not (PaperboyCapabilityKinds.Known |> Array.exists (fun kind -> String.Equals(kind, descriptor.Kind, StringComparison.OrdinalIgnoreCase))) then
                diagnostics.Add({ Path = manifestPath; Severity = "warning"; Message = $"Capability '{descriptor.Id}' uses unknown kind '{descriptor.Kind}'; it is still indexed." })

            true

    static member private TryGetMajorVersion(schemaVersion: string, major: byref<int>) =
        major <- 0
        let head = schemaVersion.Split('.', StringSplitOptions.RemoveEmptyEntries) |> Array.tryHead

        match head with
        | Some value -> Int32.TryParse(value, &major)
        | None -> false

    static member private AddProfileRoot(roots: ResizeArray<string>, folder: Environment.SpecialFolder) =
        let basePath = Environment.GetFolderPath(folder)

        if not (String.IsNullOrWhiteSpace(basePath)) then
            roots.Add(Path.Combine(basePath, "Paperboy", "extensions"))

    static member private NormalizeRoot(root: string) =
        try
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
        with
        | :? ArgumentException -> ""
        | :? NotSupportedException -> ""
        | :? PathTooLongException -> ""

    static member private NonNullString(value: string | null) =
        match value with
        | null -> ""
        | value -> value
