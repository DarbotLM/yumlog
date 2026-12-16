namespace Yumlog.WidgetStudio.Domain

open System
open System.Collections.Generic
open System.Reflection
open System.Text.Json
open System.Text.Json.Serialization

[<AbstractClass; Sealed>]
type WidgetStudioSchema =
    static member Version = "1.1"
    static member BaselineVersion = "1.0"
    static member CapabilityVersion = "1.1"
    static member ProjectSchemaId = "https://darbotlabs.github.io/yumlog/widget-studio.project.schema.json"
    static member SupportedVersions = [| WidgetStudioSchema.BaselineVersion; WidgetStudioSchema.CapabilityVersion |]

    static member IsSupportedVersion(version: string) =
        not (String.IsNullOrWhiteSpace(version))
        && (WidgetStudioSchema.SupportedVersions |> Array.exists (fun candidate -> String.Equals(candidate, version, StringComparison.OrdinalIgnoreCase)))

    static member SupportsCapabilities(version: string) =
        let mutable major = 0
        let mutable minor = 0
        WidgetStudioSchema.TryParseVersion(version, &major, &minor) && (major > 1 || (major = 1 && minor >= 1))

    static member TryParseVersion(version: string, major: byref<int>, minor: byref<int>) =
        major <- 0
        minor <- 0

        if String.IsNullOrWhiteSpace(version) then
            false
        else
            let segments = version.Split('.')
            segments.Length = 2
            && Int32.TryParse(segments.[0], &major)
            && Int32.TryParse(segments.[1], &minor)
            && major >= 0
            && minor >= 0

[<AbstractClass; Sealed>]
type WidgetStudioBuild =
    static let productVersion =
        let assembly = typeof<WidgetStudioBuild>.Assembly

        let assemblyVersion () =
            match assembly.GetName().Version with
            | null -> "0.0.0"
            | version -> $"{version.Major}.{version.Minor}.{max version.Build 0}"

        match assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
        | null -> assemblyVersion ()
        | informational ->
            let value = informational.InformationalVersion
            if String.IsNullOrWhiteSpace(value) then
                assemblyVersion ()
            else
                let plus = value.IndexOf('+')
                if plus > 0 then value.Substring(0, plus) else value

    static member ProductVersion = productVersion

[<AbstractClass; Sealed>]
type WidgetStudioJson =
    static let options =
        let value = JsonSerializerOptions()
        value.AllowTrailingCommas <- true
        value.PropertyNameCaseInsensitive <- true
        value.PropertyNamingPolicy <- JsonNamingPolicy.CamelCase
        value.ReadCommentHandling <- JsonCommentHandling.Skip
        value.WriteIndented <- true
        value

    static member Options = options

[<CLIMutable>]
type CapabilityActivation =
    { Mode: string
      IntervalSeconds: int
      EventTopic: string
      Schedule: string }

[<CLIMutable>]
type WidgetCapability =
    { Id: string
      Kind: string
      DisplayName: string
      Description: string
      ContractVersion: string
      Provider: string
      EntryPoint: string
      Transport: string
      Stability: string
      Permissions: string array
      Requires: string array
      InputSchemaUri: string
      OutputSchemaUri: string
      Tags: string array
      ReplacedBy: string
      Activation: CapabilityActivation
      Config: Nullable<JsonElement> }

[<CLIMutable>]
type WidgetStudioProject =
    { SchemaVersion: string
      ProjectId: string
      Name: string
      Version: string
      Owner: string
      Widget: WidgetDefinition
      Package: WidgetPackageDefinition
      HandoffNotes: string array
      Extensions: Dictionary<string, JsonElement> }

and [<CLIMutable>] WidgetDefinition =
    { Id: string
      DisplayName: string
      Description: string
      Kind: string
      Tags: string array
      DataSources: WidgetDataSource array
      AcpActions: AcpActionDefinition array
      ApimBindings: ApimOperationBinding array
      Capabilities: WidgetCapability array
      Render: RenderSchema
      RefreshCadence: RefreshCadence }

and [<CLIMutable>] WidgetDataSource =
    { Id: string
      Type: string
      DisplayName: string
      BindingRef: string
      PayloadSchemaUri: string
      RefreshPolicy: string
      SamplePayload: Nullable<JsonElement> }

and [<CLIMutable>] AcpActionDefinition =
    { Id: string
      DisplayName: string
      Capability: string
      EnvelopeSchemaUri: string
      InputSchemaUri: string
      OutputSchemaUri: string
      Permission: string
      TargetDataSourceId: string }

and [<CLIMutable>] ApimOperationBinding =
    { Id: string
      BackendId: string
      OperationId: string
      Method: string
      Route: string
      BaseUrl: string
      AuthScheme: string
      RequestSchemaUri: string
      ResponseSchemaUri: string
      PolicyTags: string array }

and [<CLIMutable>] RenderSchema =
    { SchemaUri: string
      Layout: string
      Theme: string
      States: RenderState array
      Bindings: RenderBinding array }

and [<CLIMutable>] RenderState =
    { Id: string
      Title: string
      Intent: string
      VisibleWhen: string array }

and [<CLIMutable>] RenderBinding =
    { Id: string
      SourceId: string
      FieldPath: string
      Target: string
      Format: string }

and [<CLIMutable>] RefreshCadence =
    { Mode: string
      IntervalSeconds: int
      JitterSeconds: int
      StaleAfterSeconds: int
      Cron: string
      EventTopic: string }

and WidgetPackageDefinition() =
    member val PackageId = "" with get, set
    member val Format = "yumlog.widget.v1+zip" with get, set
    member val IncludePreview = true with get, set
    member val IncludeSchemas = true with get, set
    member val IncludeCapabilityIndex = true with get, set

module internal WidgetStudioModelNormalization =
    let private orEmpty (value: string) =
        if obj.ReferenceEquals(value, null) then "" else value

    let private orEmptyArray<'T> (values: 'T array) =
        if obj.ReferenceEquals(values, null) then [||] else values

    let private orOrdinalDictionary (values: Dictionary<string, JsonElement>) =
        if obj.ReferenceEquals(values, null) then
            Dictionary<string, JsonElement>(StringComparer.Ordinal)
        else
            values

    let hasJsonValue (value: Nullable<JsonElement>) =
        value.HasValue

    let normalizeActivation (activation: CapabilityActivation) =
        let value =
            if obj.ReferenceEquals(box activation, null) then
                { Mode = "manual"
                  IntervalSeconds = 0
                  EventTopic = ""
                  Schedule = "" }
            else
                activation

        { Mode = orEmpty value.Mode
          IntervalSeconds = value.IntervalSeconds
          EventTopic = orEmpty value.EventTopic
          Schedule = orEmpty value.Schedule }

    let normalizeCapability (capability: WidgetCapability) =
        let value =
            if obj.ReferenceEquals(box capability, null) then
                { Id = ""
                  Kind = "tool"
                  DisplayName = ""
                  Description = ""
                  ContractVersion = WidgetCapabilityContract.CurrentContractVersion
                  Provider = ""
                  EntryPoint = ""
                  Transport = "inProcess"
                  Stability = "experimental"
                  Permissions = [||]
                  Requires = [||]
                  InputSchemaUri = ""
                  OutputSchemaUri = ""
                  Tags = [||]
                  ReplacedBy = ""
                  Activation = normalizeActivation Unchecked.defaultof<CapabilityActivation>
                  Config = Nullable<JsonElement>() }
            else
                capability

        { Id = orEmpty value.Id
          Kind = if String.IsNullOrWhiteSpace(value.Kind) then "tool" else value.Kind
          DisplayName = orEmpty value.DisplayName
          Description = orEmpty value.Description
          ContractVersion =
              if String.IsNullOrWhiteSpace(value.ContractVersion) then
                  WidgetCapabilityContract.CurrentContractVersion
              else
                  value.ContractVersion
          Provider = orEmpty value.Provider
          EntryPoint = orEmpty value.EntryPoint
          Transport = if String.IsNullOrWhiteSpace(value.Transport) then "inProcess" else value.Transport
          Stability = if String.IsNullOrWhiteSpace(value.Stability) then "experimental" else value.Stability
          Permissions = orEmptyArray value.Permissions
          Requires = orEmptyArray value.Requires
          InputSchemaUri = orEmpty value.InputSchemaUri
          OutputSchemaUri = orEmpty value.OutputSchemaUri
          Tags = orEmptyArray value.Tags
          ReplacedBy = orEmpty value.ReplacedBy
          Activation = normalizeActivation value.Activation
          Config = value.Config }

    let normalizeDataSource (source: WidgetDataSource) =
        let value =
            if obj.ReferenceEquals(box source, null) then
                { Id = ""
                  Type = ""
                  DisplayName = ""
                  BindingRef = ""
                  PayloadSchemaUri = ""
                  RefreshPolicy = "inherit"
                  SamplePayload = Nullable<JsonElement>() }
            else
                source

        { Id = orEmpty value.Id
          Type = orEmpty value.Type
          DisplayName = orEmpty value.DisplayName
          BindingRef = orEmpty value.BindingRef
          PayloadSchemaUri = orEmpty value.PayloadSchemaUri
          RefreshPolicy = if String.IsNullOrWhiteSpace(value.RefreshPolicy) then "inherit" else value.RefreshPolicy
          SamplePayload = value.SamplePayload }

    let normalizeAcpAction (action: AcpActionDefinition) =
        let value =
            if obj.ReferenceEquals(box action, null) then
                { Id = ""
                  DisplayName = ""
                  Capability = ""
                  EnvelopeSchemaUri = ""
                  InputSchemaUri = ""
                  OutputSchemaUri = ""
                  Permission = "invoke"
                  TargetDataSourceId = "" }
            else
                action

        { Id = orEmpty value.Id
          DisplayName = orEmpty value.DisplayName
          Capability = orEmpty value.Capability
          EnvelopeSchemaUri = orEmpty value.EnvelopeSchemaUri
          InputSchemaUri = orEmpty value.InputSchemaUri
          OutputSchemaUri = orEmpty value.OutputSchemaUri
          Permission = if String.IsNullOrWhiteSpace(value.Permission) then "invoke" else value.Permission
          TargetDataSourceId = orEmpty value.TargetDataSourceId }

    let normalizeApimBinding (binding: ApimOperationBinding) =
        let value =
            if obj.ReferenceEquals(box binding, null) then
                { Id = ""
                  BackendId = ""
                  OperationId = ""
                  Method = "GET"
                  Route = ""
                  BaseUrl = ""
                  AuthScheme = "none"
                  RequestSchemaUri = ""
                  ResponseSchemaUri = ""
                  PolicyTags = [||] }
            else
                binding

        { Id = orEmpty value.Id
          BackendId = orEmpty value.BackendId
          OperationId = orEmpty value.OperationId
          Method = if String.IsNullOrWhiteSpace(value.Method) then "GET" else value.Method
          Route = orEmpty value.Route
          BaseUrl = orEmpty value.BaseUrl
          AuthScheme = if String.IsNullOrWhiteSpace(value.AuthScheme) then "none" else value.AuthScheme
          RequestSchemaUri = orEmpty value.RequestSchemaUri
          ResponseSchemaUri = orEmpty value.ResponseSchemaUri
          PolicyTags = orEmptyArray value.PolicyTags }

    let normalizeRenderState (state: RenderState) =
        let value =
            if obj.ReferenceEquals(box state, null) then
                { Id = ""
                  Title = ""
                  Intent = ""
                  VisibleWhen = [||] }
            else
                state

        { Id = orEmpty value.Id
          Title = orEmpty value.Title
          Intent = orEmpty value.Intent
          VisibleWhen = orEmptyArray value.VisibleWhen }

    let normalizeRenderBinding (binding: RenderBinding) =
        let value =
            if obj.ReferenceEquals(box binding, null) then
                { Id = ""
                  SourceId = ""
                  FieldPath = ""
                  Target = ""
                  Format = "text" }
            else
                binding

        { Id = orEmpty value.Id
          SourceId = orEmpty value.SourceId
          FieldPath = orEmpty value.FieldPath
          Target = orEmpty value.Target
          Format = if String.IsNullOrWhiteSpace(value.Format) then "text" else value.Format }

    let normalizeRenderSchema (render: RenderSchema) =
        let value =
            if obj.ReferenceEquals(box render, null) then
                { SchemaUri = "urn:yumlog:widget:render:v1"
                  Layout = "card"
                  Theme = "paperboy"
                  States = [||]
                  Bindings = [||] }
            else
                render

        { SchemaUri = if String.IsNullOrWhiteSpace(value.SchemaUri) then "urn:yumlog:widget:render:v1" else value.SchemaUri
          Layout = if String.IsNullOrWhiteSpace(value.Layout) then "card" else value.Layout
          Theme = if String.IsNullOrWhiteSpace(value.Theme) then "paperboy" else value.Theme
          States = value.States |> orEmptyArray |> Array.map normalizeRenderState
          Bindings = value.Bindings |> orEmptyArray |> Array.map normalizeRenderBinding }

    let normalizeRefreshCadence (cadence: RefreshCadence) =
        let value =
            if obj.ReferenceEquals(box cadence, null) then
                { Mode = "manual"
                  IntervalSeconds = 0
                  JitterSeconds = 0
                  StaleAfterSeconds = 0
                  Cron = ""
                  EventTopic = "" }
            else
                cadence

        { Mode = if String.IsNullOrWhiteSpace(value.Mode) then "manual" else value.Mode
          IntervalSeconds = value.IntervalSeconds
          JitterSeconds = value.JitterSeconds
          StaleAfterSeconds = value.StaleAfterSeconds
          Cron = orEmpty value.Cron
          EventTopic = orEmpty value.EventTopic }

    let normalizePackage (packageDefinition: WidgetPackageDefinition) =
        let value = if obj.ReferenceEquals(packageDefinition, null) then WidgetPackageDefinition() else packageDefinition
        value.PackageId <- orEmpty value.PackageId
        value.Format <- if String.IsNullOrWhiteSpace(value.Format) then "yumlog.widget.v1+zip" else value.Format
        value

    let normalizeWidget (widget: WidgetDefinition) =
        let value =
            if obj.ReferenceEquals(box widget, null) then
                { Id = ""
                  DisplayName = ""
                  Description = ""
                  Kind = "adaptiveLiveTile"
                  Tags = [||]
                  DataSources = [||]
                  AcpActions = [||]
                  ApimBindings = [||]
                  Capabilities = [||]
                  Render = normalizeRenderSchema Unchecked.defaultof<RenderSchema>
                  RefreshCadence = normalizeRefreshCadence Unchecked.defaultof<RefreshCadence> }
            else
                widget

        { Id = orEmpty value.Id
          DisplayName = orEmpty value.DisplayName
          Description = orEmpty value.Description
          Kind = if String.IsNullOrWhiteSpace(value.Kind) then "adaptiveLiveTile" else value.Kind
          Tags = orEmptyArray value.Tags
          DataSources = value.DataSources |> orEmptyArray |> Array.map normalizeDataSource
          AcpActions = value.AcpActions |> orEmptyArray |> Array.map normalizeAcpAction
          ApimBindings = value.ApimBindings |> orEmptyArray |> Array.map normalizeApimBinding
          Capabilities = value.Capabilities |> orEmptyArray |> Array.map normalizeCapability
          Render = normalizeRenderSchema value.Render
          RefreshCadence = normalizeRefreshCadence value.RefreshCadence }

    let normalizeProject (project: WidgetStudioProject) =
        let value =
            if obj.ReferenceEquals(box project, null) then
                { SchemaVersion = WidgetStudioSchema.Version
                  ProjectId = ""
                  Name = ""
                  Version = WidgetStudioBuild.ProductVersion
                  Owner = ""
                  Widget = normalizeWidget Unchecked.defaultof<WidgetDefinition>
                  Package = normalizePackage Unchecked.defaultof<WidgetPackageDefinition>
                  HandoffNotes = [||]
                  Extensions = Dictionary<string, JsonElement>(StringComparer.Ordinal) }
            else
                project

        { SchemaVersion = if String.IsNullOrWhiteSpace(value.SchemaVersion) then WidgetStudioSchema.Version else value.SchemaVersion
          ProjectId = orEmpty value.ProjectId
          Name = orEmpty value.Name
          Version = if String.IsNullOrWhiteSpace(value.Version) then WidgetStudioBuild.ProductVersion else value.Version
          Owner = orEmpty value.Owner
          Widget = normalizeWidget value.Widget
          Package = normalizePackage value.Package
          HandoffNotes = orEmptyArray value.HandoffNotes
          Extensions = orOrdinalDictionary value.Extensions }

[<CLIMutable>]
type WidgetCapabilityIndexEntry =
    { Id: string
      Kind: string
      DisplayName: string
      Description: string
      ContractVersion: string
      Provider: string
      EntryPoint: string
      Transport: string
      Stability: string
      Permissions: string array
      Requires: string array
      InputSchemaUri: string
      OutputSchemaUri: string
      Tags: string array
      Activation: CapabilityActivation
      VendorExtension: bool
      [<JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)>]
      Config: Nullable<JsonElement> }

[<CLIMutable>]
type WidgetCapabilityIndex =
    { SchemaUri: string
      ContractSchemaId: string
      ProjectSchemaVersion: string
      SupportedContractMajor: int
      WidgetId: string
      PackageId: string
      GeneratedUtc: DateTimeOffset
      CountsByKind: Dictionary<string, int>
      Capabilities: WidgetCapabilityIndexEntry array }
    with
        static member Create(project: WidgetStudioProject) =
            WidgetCapabilityIndex.Create(project, DateTimeOffset.UtcNow)

        static member Create(project: WidgetStudioProject, generatedUtc: DateTimeOffset) =
            let project = WidgetStudioModelNormalization.normalizeProject project
            let capabilities = project.Widget.Capabilities
            let totals = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)

            for capability in capabilities do
                match totals.TryGetValue(capability.Kind) with
                | true, count -> totals.[capability.Kind] <- count + 1
                | false, _ -> totals.[capability.Kind] <- 1

            let counts = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            totals.Keys
            |> Seq.sortWith (fun left right -> StringComparer.OrdinalIgnoreCase.Compare(left, right))
            |> Seq.iter (fun kind -> counts.[kind] <- totals.[kind])

            let entries =
                capabilities
                |> Array.map (fun capability ->
                    { Id = capability.Id
                      Kind = capability.Kind
                      DisplayName = capability.DisplayName
                      Description = capability.Description
                      ContractVersion = capability.ContractVersion
                      Provider = capability.Provider
                      EntryPoint = capability.EntryPoint
                      Transport = capability.Transport
                      Stability = capability.Stability
                      Permissions = capability.Permissions
                      Requires = capability.Requires
                      InputSchemaUri = capability.InputSchemaUri
                      OutputSchemaUri = capability.OutputSchemaUri
                      Tags = capability.Tags
                      Activation = capability.Activation
                      VendorExtension = WidgetCapabilityContract.IsVendorExtension(capability.Kind)
                      Config = capability.Config })

            { SchemaUri = WidgetCapabilityContract.IndexSchemaUri
              ContractSchemaId = WidgetCapabilityContract.ContractSchemaId
              ProjectSchemaVersion = project.SchemaVersion
              SupportedContractMajor = WidgetCapabilityContract.SupportedContractMajor
              WidgetId = project.Widget.Id
              PackageId = project.Package.PackageId
              GeneratedUtc = generatedUtc
              CountsByKind = counts
              Capabilities = entries }
