namespace Yumlog.WidgetStudio.Validation

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open Yumlog.WidgetStudio.Domain

[<CLIMutable>]
type WidgetValidationIssue =
    { Severity: string
      Path: string
      Code: string
      Message: string }

[<CLIMutable>]
type WidgetValidationReport =
    { Issues: WidgetValidationIssue array }
    with
        member this.IsValid =
            this.Issues
            |> Array.exists (fun issue -> String.Equals(issue.Severity, "error", StringComparison.OrdinalIgnoreCase))
            |> not

module private WidgetStudioValidatorImpl =
    let supportedDataSourceTypes =
        HashSet<string>([| "apimOperation"; "acpEnvelope"; "staticJson"; "mdkgLayer" |], StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    let supportedWidgetKinds =
        HashSet<string>([| "adaptiveLiveTile"; "paperboyLiveTile"; "dashboardTile"; "agentCardTile" |], StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    let supportedMethods =
        HashSet<string>([| "GET"; "POST"; "PUT"; "PATCH"; "DELETE" |], StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    let supportedRefreshModes =
        HashSet<string>([| "manual"; "interval"; "cron"; "eventDriven" |], StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    let supportedLayouts =
        HashSet<string>([| "card"; "grid"; "hero"; "list"; "stack" |], StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    let supportedPermissions =
        HashSet<string>([| "read"; "invoke"; "write"; "admin" |], StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    let widgetIdRegex = Regex(@"^[a-z][a-z0-9]*(\.[a-z0-9][a-z0-9-]*)+$", RegexOptions.Compiled)
    let extensionKeyRegex = Regex("^x-[a-z0-9]+([.-][a-z0-9]+)*$", RegexOptions.Compiled)

    let required value path code (issues: ResizeArray<WidgetValidationIssue>) =
        if String.IsNullOrWhiteSpace(value) then
            issues.Add({ Severity = "error"; Path = path; Code = code; Message = "Value is required." })

    let validateId value path (issues: ResizeArray<WidgetValidationIssue>) =
        required value path "id.required" issues

        if not (String.IsNullOrWhiteSpace(value)) && not (widgetIdRegex.IsMatch(value)) then
            issues.Add(
                { Severity = "error"
                  Path = path
                  Code = "id.invalid"
                  Message = "Ids must use lower-case dot-separated semantic identifiers, for example paperboy.livetile.status." })

    let validateDuplicateIds (values: seq<string>) path code (issues: ResizeArray<WidgetValidationIssue>) =
        let counts = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)

        for value in values do
            if not (String.IsNullOrWhiteSpace(value)) then
                match counts.TryGetValue(value) with
                | true, count -> counts.[value] <- count + 1
                | false, _ -> counts.[value] <- 1

        for KeyValue(key, count) in counts do
            if count > 1 then
                issues.Add({ Severity = "error"; Path = path; Code = code; Message = $"Duplicate id '{key}'." })

    let validateOpenEnum value (known: IReadOnlySet<string>) path codePrefix label (issues: ResizeArray<WidgetValidationIssue>) =
        if String.IsNullOrWhiteSpace(value) then
            issues.Add({ Severity = "error"; Path = path; Code = $"{codePrefix}.required"; Message = "Value is required." })
        elif known.Contains(value) then
            ()
        elif WidgetCapabilityContract.IsVendorExtension(value) then
            issues.Add(
                { Severity = "warning"
                  Path = path
                  Code = $"{codePrefix}.vendorExtension"
                  Message = $"Vendor {label} '{value}' is outside the core contract; hosts may ignore it." })
        else
            issues.Add(
                { Severity = "error"
                  Path = path
                  Code = $"{codePrefix}.unsupported"
                  Message = $"Unsupported {label} '{value}'. Use a core value or an 'x-' prefixed vendor extension." })

    let validateDataSource (source: WidgetDataSource) index (apimBindingIds: HashSet<string>) (issues: ResizeArray<WidgetValidationIssue>) =
        let path = $"$.widget.dataSources[{index}]"
        validateId source.Id $"{path}.id" issues
        required source.DisplayName $"{path}.displayName" "dataSource.displayName.required" issues
        required source.Type $"{path}.type" "dataSource.type.required" issues

        if not (String.IsNullOrWhiteSpace(source.Type)) && not (supportedDataSourceTypes.Contains(source.Type)) then
            validateOpenEnum source.Type supportedDataSourceTypes $"{path}.type" "dataSource.type" "data source type" issues

        if String.Equals(source.Type, "apimOperation", StringComparison.OrdinalIgnoreCase)
           && not (apimBindingIds.Contains(source.BindingRef)) then
            issues.Add(
                { Severity = "error"
                  Path = $"{path}.bindingRef"
                  Code = "dataSource.bindingRef.missing"
                  Message = "APIM data sources must reference a declared APIM binding." })

        if String.IsNullOrWhiteSpace(source.PayloadSchemaUri) then
            issues.Add(
                { Severity = "warning"
                  Path = $"{path}.payloadSchemaUri"
                  Code = "dataSource.payloadSchemaUri.recommended"
                  Message = "A payload schema URI improves package verification." })

    let validateApimBinding (binding: ApimOperationBinding) index (issues: ResizeArray<WidgetValidationIssue>) =
        let path = $"$.widget.apimBindings[{index}]"
        validateId binding.Id $"{path}.id" issues
        required binding.BackendId $"{path}.backendId" "apimBinding.backendId.required" issues
        required binding.OperationId $"{path}.operationId" "apimBinding.operationId.required" issues
        required binding.Route $"{path}.route" "apimBinding.route.required" issues
        required binding.ResponseSchemaUri $"{path}.responseSchemaUri" "apimBinding.responseSchemaUri.required" issues

        if not (supportedMethods.Contains(binding.Method)) then
            issues.Add(
                { Severity = "error"
                  Path = $"{path}.method"
                  Code = "apimBinding.method.unsupported"
                  Message = $"Unsupported HTTP method '{binding.Method}'." })

        if not (String.IsNullOrWhiteSpace(binding.Route)) && not (binding.Route.StartsWith('/')) then
            issues.Add(
                { Severity = "error"
                  Path = $"{path}.route"
                  Code = "apimBinding.route.invalid"
                  Message = "APIM routes must start with '/'." })

        let mutable parsed = Unchecked.defaultof<Uri>
        if not (String.IsNullOrWhiteSpace(binding.BaseUrl))
           && not (Uri.TryCreate(binding.BaseUrl, UriKind.Absolute, &parsed)) then
            issues.Add(
                { Severity = "error"
                  Path = $"{path}.baseUrl"
                  Code = "apimBinding.baseUrl.invalid"
                  Message = "baseUrl must be an absolute URI when supplied." })

    let validateAcpAction (action: AcpActionDefinition) index (dataSourceIds: HashSet<string>) (issues: ResizeArray<WidgetValidationIssue>) =
        let path = $"$.widget.acpActions[{index}]"
        validateId action.Id $"{path}.id" issues
        required action.DisplayName $"{path}.displayName" "acpAction.displayName.required" issues
        required action.Capability $"{path}.capability" "acpAction.capability.required" issues
        required action.EnvelopeSchemaUri $"{path}.envelopeSchemaUri" "acpAction.envelopeSchemaUri.required" issues

        if not (supportedPermissions.Contains(action.Permission)) then
            issues.Add(
                { Severity = "error"
                  Path = $"{path}.permission"
                  Code = "acpAction.permission.unsupported"
                  Message = $"Unsupported permission '{action.Permission}'." })

        if not (String.IsNullOrWhiteSpace(action.TargetDataSourceId))
           && not (dataSourceIds.Contains(action.TargetDataSourceId)) then
            issues.Add(
                { Severity = "error"
                  Path = $"{path}.targetDataSourceId"
                  Code = "acpAction.targetDataSourceId.missing"
                  Message = "ACP action targetDataSourceId must reference a data source." })

    let validateRenderSchema (render: RenderSchema) (dataSourceIds: HashSet<string>) (issues: ResizeArray<WidgetValidationIssue>) =
        required render.SchemaUri "$.widget.render.schemaUri" "render.schemaUri.required" issues

        if not (supportedLayouts.Contains(render.Layout)) then
            validateOpenEnum render.Layout supportedLayouts "$.widget.render.layout" "render.layout" "render layout" issues

        if render.States.Length = 0 then
            issues.Add(
                { Severity = "error"
                  Path = "$.widget.render.states"
                  Code = "render.states.required"
                  Message = "At least one render state is required." })

        for i = 0 to render.States.Length - 1 do
            let state = render.States.[i]
            validateId state.Id $"$.widget.render.states[{i}].id" issues
            required state.Title $"$.widget.render.states[{i}].title" "renderState.title.required" issues
            required state.Intent $"$.widget.render.states[{i}].intent" "renderState.intent.required" issues

        if render.Bindings.Length = 0 then
            issues.Add(
                { Severity = "warning"
                  Path = "$.widget.render.bindings"
                  Code = "render.bindings.recommended"
                  Message = "Render bindings should connect data sources to preview targets." })

        for i = 0 to render.Bindings.Length - 1 do
            let binding = render.Bindings.[i]
            validateId binding.Id $"$.widget.render.bindings[{i}].id" issues
            required binding.SourceId $"$.widget.render.bindings[{i}].sourceId" "renderBinding.sourceId.required" issues
            required binding.FieldPath $"$.widget.render.bindings[{i}].fieldPath" "renderBinding.fieldPath.required" issues
            required binding.Target $"$.widget.render.bindings[{i}].target" "renderBinding.target.required" issues

            if not (String.IsNullOrWhiteSpace(binding.SourceId))
               && not (dataSourceIds.Contains(binding.SourceId)) then
                issues.Add(
                    { Severity = "error"
                      Path = $"$.widget.render.bindings[{i}].sourceId"
                      Code = "renderBinding.sourceId.missing"
                      Message = "Render binding sourceId must reference a data source." })

    let validateRefreshCadence (cadence: RefreshCadence) (issues: ResizeArray<WidgetValidationIssue>) =
        required cadence.Mode "$.widget.refreshCadence.mode" "refreshCadence.mode.required" issues

        if not (supportedRefreshModes.Contains(cadence.Mode)) then
            issues.Add(
                { Severity = "error"
                  Path = "$.widget.refreshCadence.mode"
                  Code = "refreshCadence.mode.unsupported"
                  Message = $"Unsupported refresh mode '{cadence.Mode}'." })
        elif String.Equals(cadence.Mode, "interval", StringComparison.OrdinalIgnoreCase)
             && (cadence.IntervalSeconds < 5 || cadence.IntervalSeconds > 86400) then
            issues.Add(
                { Severity = "error"
                  Path = "$.widget.refreshCadence.intervalSeconds"
                  Code = "refreshCadence.intervalSeconds.range"
                  Message = "Interval refresh requires intervalSeconds between 5 and 86400." })
        elif String.Equals(cadence.Mode, "cron", StringComparison.OrdinalIgnoreCase)
             && String.IsNullOrWhiteSpace(cadence.Cron) then
            issues.Add(
                { Severity = "error"
                  Path = "$.widget.refreshCadence.cron"
                  Code = "refreshCadence.cron.required"
                  Message = "Cron refresh requires a cron expression." })
        elif String.Equals(cadence.Mode, "eventDriven", StringComparison.OrdinalIgnoreCase)
             && String.IsNullOrWhiteSpace(cadence.EventTopic) then
            issues.Add(
                { Severity = "error"
                  Path = "$.widget.refreshCadence.eventTopic"
                  Code = "refreshCadence.eventTopic.required"
                  Message = "Event-driven refresh requires an event topic." })

    let validatePackage (packageDefinition: WidgetPackageDefinition) (widgetId: string) (issues: ResizeArray<WidgetValidationIssue>) =
        required packageDefinition.PackageId "$.package.packageId" "package.packageId.required" issues
        required packageDefinition.Format "$.package.format" "package.format.required" issues

        if not (String.IsNullOrWhiteSpace(packageDefinition.PackageId))
           && not (packageDefinition.PackageId.StartsWith(widgetId, StringComparison.OrdinalIgnoreCase)) then
            issues.Add(
                { Severity = "warning"
                  Path = "$.package.packageId"
                  Code = "package.packageId.prefix"
                  Message = "Package id should start with the widget id for deterministic handoff." })

    let validateContractVersion (capability: WidgetCapability) path (issues: ResizeArray<WidgetValidationIssue>) =
        let versionPath = $"{path}.contractVersion"
        required capability.ContractVersion versionPath "capability.contractVersion.required" issues

        if not (String.IsNullOrWhiteSpace(capability.ContractVersion)) then
            let mutable major = 0
            let mutable minor = 0
            if not (WidgetCapabilityContract.TryParseContractVersion(capability.ContractVersion, &major, &minor)) then
                issues.Add(
                    { Severity = "error"
                      Path = versionPath
                      Code = "capability.contractVersion.invalid"
                      Message = "contractVersion must use major.minor or major.minor.patch form." })
            elif major > WidgetCapabilityContract.SupportedContractMajor then
                issues.Add(
                    { Severity = "error"
                      Path = versionPath
                      Code = "capability.contractVersion.unsupported"
                      Message = $"Capability contract major {major} exceeds the supported major {WidgetCapabilityContract.SupportedContractMajor}." })
            elif major < WidgetCapabilityContract.SupportedContractMajor then
                issues.Add(
                    { Severity = "warning"
                      Path = versionPath
                      Code = "capability.contractVersion.prerelease"
                      Message = $"Capability contract major {major} is pre-release; hosts may reject it in a future increment." })

    let validatePermissions (capability: WidgetCapability) path (issues: ResizeArray<WidgetValidationIssue>) =
        if capability.Permissions.Length = 0 then
            issues.Add(
                { Severity = "warning"
                  Path = $"{path}.permissions"
                  Code = "capability.permissions.recommended"
                  Message = "Declare least-privilege permissions so hosts can gate invocation." })
        else
            for i = 0 to capability.Permissions.Length - 1 do
                let permission = capability.Permissions.[i]
                if not (supportedPermissions.Contains(permission)) then
                    issues.Add(
                        { Severity = "error"
                          Path = $"{path}.permissions[{i}]"
                          Code = "capability.permission.unsupported"
                          Message = $"Unsupported permission '{permission}'." })

    let validateEntryPoint (capability: WidgetCapability) path (issues: ResizeArray<WidgetValidationIssue>) =
        let entryPointPath = $"{path}.entryPoint"
        let isInProcess = String.Equals(capability.Transport, "inProcess", StringComparison.OrdinalIgnoreCase)

        if String.IsNullOrWhiteSpace(capability.EntryPoint) then
            if not isInProcess then
                issues.Add(
                    { Severity = "error"
                      Path = entryPointPath
                      Code = "capability.entryPoint.required"
                      Message = $"Transport '{capability.Transport}' requires an entryPoint." })
        else
            let mutable parsed = Unchecked.defaultof<Uri>
            if WidgetCapabilityContract.RemoteTransports.Contains(capability.Transport)
               && not (Uri.TryCreate(capability.EntryPoint, UriKind.Absolute, &parsed)) then
                issues.Add(
                    { Severity = "error"
                      Path = entryPointPath
                      Code = "capability.entryPoint.invalid"
                      Message = $"Transport '{capability.Transport}' requires an absolute URI or URN entryPoint." })

    let validateStability (capability: WidgetCapability) path (issues: ResizeArray<WidgetValidationIssue>) =
        let stabilityPath = $"{path}.stability"

        if not (WidgetCapabilityContract.Stabilities.Contains(capability.Stability)) then
            issues.Add(
                { Severity = "error"
                  Path = stabilityPath
                  Code = "capability.stability.unsupported"
                  Message = $"Unsupported stability '{capability.Stability}'." })
        elif not (String.Equals(capability.Stability, "deprecated", StringComparison.OrdinalIgnoreCase)) then
            if not (String.IsNullOrWhiteSpace(capability.ReplacedBy)) then
                issues.Add(
                    { Severity = "warning"
                      Path = $"{path}.replacedBy"
                      Code = "capability.replacedBy.unexpected"
                      Message = "replacedBy is only meaningful for deprecated capabilities." })
        else
            issues.Add(
                { Severity = "warning"
                  Path = stabilityPath
                  Code = "capability.stability.deprecated"
                  Message = $"Capability '{capability.Id}' is deprecated and should be removed before promotion." })

            if String.IsNullOrWhiteSpace(capability.ReplacedBy) then
                issues.Add(
                    { Severity = "warning"
                      Path = $"{path}.replacedBy"
                      Code = "capability.replacedBy.recommended"
                      Message = "Deprecated capabilities should declare a replacement id." })

    let validateCapabilitySchemas (capability: WidgetCapability) path (issues: ResizeArray<WidgetValidationIssue>) =
        if WidgetCapabilityContract.SchemaBearingKinds.Contains(capability.Kind) then
            if String.IsNullOrWhiteSpace(capability.InputSchemaUri) then
                issues.Add(
                    { Severity = "warning"
                      Path = $"{path}.inputSchemaUri"
                      Code = "capability.inputSchemaUri.recommended"
                      Message = $"Capability kind '{capability.Kind}' should declare an input schema URI." })

            if String.IsNullOrWhiteSpace(capability.OutputSchemaUri) then
                issues.Add(
                    { Severity = "warning"
                      Path = $"{path}.outputSchemaUri"
                      Code = "capability.outputSchemaUri.recommended"
                      Message = $"Capability kind '{capability.Kind}' should declare an output schema URI." })

    let validateActivation (capability: WidgetCapability) path (issues: ResizeArray<WidgetValidationIssue>) =
        let activation = capability.Activation
        let activationPath = $"{path}.activation"

        required activation.Mode $"{activationPath}.mode" "capability.activation.mode.required" issues

        if not (String.IsNullOrWhiteSpace(activation.Mode)) then
            if not (WidgetCapabilityContract.ActivationModes.Contains(activation.Mode)) then
                issues.Add(
                    { Severity = "error"
                      Path = $"{activationPath}.mode"
                      Code = "capability.activation.mode.unsupported"
                      Message = $"Unsupported activation mode '{activation.Mode}'." })
            else
                let isInterval = String.Equals(activation.Mode, "interval", StringComparison.OrdinalIgnoreCase)
                let isEvent = String.Equals(activation.Mode, "event", StringComparison.OrdinalIgnoreCase)
                let isContinuous = String.Equals(activation.Mode, "continuous", StringComparison.OrdinalIgnoreCase)

                if isInterval && (activation.IntervalSeconds < 5 || activation.IntervalSeconds > 86400) then
                    issues.Add(
                        { Severity = "error"
                          Path = $"{activationPath}.intervalSeconds"
                          Code = "capability.activation.intervalSeconds.range"
                          Message = "Interval activation requires intervalSeconds between 5 and 86400." })

                if isEvent && String.IsNullOrWhiteSpace(activation.EventTopic) then
                    issues.Add(
                        { Severity = "error"
                          Path = $"{activationPath}.eventTopic"
                          Code = "capability.activation.eventTopic.required"
                          Message = "Event activation requires an event topic." })

                if isContinuous
                   && activation.IntervalSeconds <= 0
                   && String.IsNullOrWhiteSpace(activation.EventTopic)
                   && String.IsNullOrWhiteSpace(activation.Schedule) then
                    issues.Add(
                        { Severity = "error"
                          Path = activationPath
                          Code = "capability.activation.continuous.incomplete"
                          Message = "Continuous activation requires intervalSeconds, an event topic, or a schedule." })

                if String.Equals(capability.Kind, "continuousAi", StringComparison.OrdinalIgnoreCase)
                   && not (isInterval || isEvent || isContinuous) then
                    issues.Add(
                        { Severity = "error"
                          Path = $"{activationPath}.mode"
                          Code = "capability.continuousAi.activation"
                          Message = "continuousAi capabilities require interval, event, or continuous activation." })

    let validateCapability (capability: WidgetCapability) index (knownReferences: HashSet<string>) (issues: ResizeArray<WidgetValidationIssue>) =
        let path = $"$.widget.capabilities[{index}]"

        validateId capability.Id $"{path}.id" issues
        required capability.DisplayName $"{path}.displayName" "capability.displayName.required" issues
        validateOpenEnum capability.Kind WidgetCapabilityContract.Kinds $"{path}.kind" "capability.kind" "capability kind" issues
        validateOpenEnum capability.Transport WidgetCapabilityContract.Transports $"{path}.transport" "capability.transport" "capability transport" issues

        if String.IsNullOrWhiteSpace(capability.Description) then
            issues.Add(
                { Severity = "warning"
                  Path = $"{path}.description"
                  Code = "capability.description.recommended"
                  Message = "A description improves agent discovery of this capability." })

        if String.IsNullOrWhiteSpace(capability.Provider) then
            issues.Add(
                { Severity = "warning"
                  Path = $"{path}.provider"
                  Code = "capability.provider.recommended"
                  Message = "Declare the providing component so hosts can attribute the capability." })

        validateContractVersion capability path issues
        validatePermissions capability path issues
        validateEntryPoint capability path issues
        validateStability capability path issues
        validateCapabilitySchemas capability path issues
        validateActivation capability path issues

        for i = 0 to capability.Requires.Length - 1 do
            let requirement = capability.Requires.[i]
            let requirePath = $"{path}.requires[{i}]"

            if String.IsNullOrWhiteSpace(requirement) then
                issues.Add(
                    { Severity = "error"
                      Path = requirePath
                      Code = "capability.requires.empty"
                      Message = "Requirement ids cannot be empty." })
            elif String.Equals(requirement, capability.Id, StringComparison.OrdinalIgnoreCase) then
                issues.Add(
                    { Severity = "error"
                      Path = requirePath
                      Code = "capability.requires.selfReference"
                      Message = "A capability cannot require itself." })
            elif not (knownReferences.Contains(requirement)) then
                issues.Add(
                    { Severity = "error"
                      Path = requirePath
                      Code = "capability.requires.missing"
                      Message = $"Requirement '{requirement}' must reference a capability, data source, ACP action, or APIM binding id." })

    let validateCapabilityCycles (capabilities: WidgetCapability array) (capabilityIds: HashSet<string>) (issues: ResizeArray<WidgetValidationIssue>) =
        let edges = Dictionary<string, string array>(StringComparer.OrdinalIgnoreCase)

        for capability in capabilities do
            if not (String.IsNullOrWhiteSpace(capability.Id)) then
                let requirements =
                    capability.Requires
                    |> Array.filter (fun requirement -> capabilityIds.Contains(requirement))

                match edges.TryGetValue(capability.Id) with
                | true, existing -> edges.[capability.Id] <- Array.append existing requirements
                | false, _ -> edges.[capability.Id] <- requirements

        let visiting = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let visited = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let reported = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        let rec walk id =
            if visited.Contains(id) then
                ()
            elif not (visiting.Add(id)) then
                if reported.Add(id) then
                    issues.Add(
                        { Severity = "error"
                          Path = "$.widget.capabilities"
                          Code = "capability.requires.cycle"
                          Message = $"Capability requirement cycle detected at '{id}'." })
            else
                match edges.TryGetValue(id) with
                | true, requirements ->
                    for next in requirements do
                        walk next
                | false, _ -> ()

                visiting.Remove(id) |> ignore
                visited.Add(id) |> ignore

        for id in edges.Keys do
            walk id

    let validateCapabilities (project: WidgetStudioProject) (dataSourceIds: HashSet<string>) (acpActionIds: HashSet<string>) (apimBindingIds: HashSet<string>) (issues: ResizeArray<WidgetValidationIssue>) =
        let capabilities = project.Widget.Capabilities
        if capabilities.Length > 0 then
            if not (WidgetStudioSchema.SupportsCapabilities(project.SchemaVersion)) then
                issues.Add(
                    { Severity = "error"
                      Path = "$.widget.capabilities"
                      Code = "capability.schemaVersion.unsupported"
                      Message = $"Capability contracts require schemaVersion {WidgetStudioSchema.CapabilityVersion} or later." })

            validateDuplicateIds (capabilities |> Seq.map (fun capability -> capability.Id)) "$.widget.capabilities" "capability.id.duplicate" issues

            let capabilityIds = HashSet<string>(StringComparer.OrdinalIgnoreCase)
            for capability in capabilities do
                if not (String.IsNullOrWhiteSpace(capability.Id)) then
                    capabilityIds.Add(capability.Id) |> ignore

            let knownReferences = HashSet<string>(capabilityIds, StringComparer.OrdinalIgnoreCase)
            knownReferences.UnionWith(dataSourceIds)
            knownReferences.UnionWith(acpActionIds)
            knownReferences.UnionWith(apimBindingIds)

            for collision in capabilityIds do
                if dataSourceIds.Contains(collision) || acpActionIds.Contains(collision) || apimBindingIds.Contains(collision) then
                    issues.Add(
                        { Severity = "error"
                          Path = "$.widget.capabilities"
                          Code = "capability.id.collision"
                          Message = $"Capability id '{collision}' collides with a data source, ACP action, or APIM binding id and would make requirement references ambiguous." })

            for i = 0 to capabilities.Length - 1 do
                validateCapability capabilities.[i] i knownReferences issues

            validateCapabilityCycles capabilities capabilityIds issues

    let validateExtensions (extensions: Dictionary<string, JsonElement>) schemaVersion path (issues: ResizeArray<WidgetValidationIssue>) =
        if extensions.Count > 0 then
            if not (WidgetStudioSchema.SupportsCapabilities(schemaVersion)) then
                issues.Add(
                    { Severity = "error"
                      Path = path
                      Code = "extensions.schemaVersion.unsupported"
                      Message = $"Vendor extension bags require schemaVersion {WidgetStudioSchema.CapabilityVersion} or later." })

            for key in extensions.Keys do
                if not (extensionKeyRegex.IsMatch(key)) then
                    let issuePath = path + "['" + key + "']"
                    issues.Add(
                        { Severity = "error"
                          Path = issuePath
                          Code = "extensions.key.invalid"
                          Message = "Extension keys must be namespaced, for example x-yumlog.mdkg." })

[<AbstractClass; Sealed>]
type WidgetStudioValidator =
    static member Load(manifestPath: string) =
        use stream = File.OpenRead(manifestPath)
        match JsonSerializer.Deserialize<WidgetStudioProject>(stream, WidgetStudioJson.Options) with
        | null -> invalidOp $"Widget Studio manifest was empty: {manifestPath}"
        | project -> WidgetStudioModelNormalization.normalizeProject project

    static member Validate(project: WidgetStudioProject) =
        let project = WidgetStudioModelNormalization.normalizeProject project
        let issues = ResizeArray<WidgetValidationIssue>()
        let error path code message = issues.Add({ Severity = "error"; Path = path; Code = code; Message = message })

        WidgetStudioValidatorImpl.required project.SchemaVersion "$.schemaVersion" "schemaVersion.required" issues
        if not (WidgetStudioSchema.IsSupportedVersion(project.SchemaVersion)) then
            error "$.schemaVersion" "schemaVersion.unsupported" ("Expected schemaVersion to be one of: " + String.Join(", ", WidgetStudioSchema.SupportedVersions) + ".")

        WidgetStudioValidatorImpl.validateId project.ProjectId "$.projectId" issues
        WidgetStudioValidatorImpl.required project.Name "$.name" "name.required" issues
        WidgetStudioValidatorImpl.required project.Version "$.version" "version.required" issues

        let widget = project.Widget
        WidgetStudioValidatorImpl.validateId widget.Id "$.widget.id" issues
        WidgetStudioValidatorImpl.required widget.DisplayName "$.widget.displayName" "widget.displayName.required" issues
        WidgetStudioValidatorImpl.required widget.Description "$.widget.description" "widget.description.required" issues
        WidgetStudioValidatorImpl.validateOpenEnum widget.Kind WidgetStudioValidatorImpl.supportedWidgetKinds "$.widget.kind" "widget.kind" "widget kind" issues

        WidgetStudioValidatorImpl.validateDuplicateIds (widget.DataSources |> Seq.map (fun source -> source.Id)) "$.widget.dataSources" "dataSource.id.duplicate" issues
        WidgetStudioValidatorImpl.validateDuplicateIds (widget.AcpActions |> Seq.map (fun action -> action.Id)) "$.widget.acpActions" "acpAction.id.duplicate" issues
        WidgetStudioValidatorImpl.validateDuplicateIds (widget.ApimBindings |> Seq.map (fun binding -> binding.Id)) "$.widget.apimBindings" "apimBinding.id.duplicate" issues
        WidgetStudioValidatorImpl.validateDuplicateIds (widget.Render.States |> Seq.map (fun state -> state.Id)) "$.widget.render.states" "renderState.id.duplicate" issues
        WidgetStudioValidatorImpl.validateDuplicateIds (widget.Render.Bindings |> Seq.map (fun binding -> binding.Id)) "$.widget.render.bindings" "renderBinding.id.duplicate" issues

        let dataSourceIds = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let apimBindingIds = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let acpActionIds = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        for source in widget.DataSources do
            if not (String.IsNullOrWhiteSpace(source.Id)) then
                dataSourceIds.Add(source.Id) |> ignore

        for binding in widget.ApimBindings do
            if not (String.IsNullOrWhiteSpace(binding.Id)) then
                apimBindingIds.Add(binding.Id) |> ignore

        for action in widget.AcpActions do
            if not (String.IsNullOrWhiteSpace(action.Id)) then
                acpActionIds.Add(action.Id) |> ignore

        if widget.DataSources.Length = 0 then
            error "$.widget.dataSources" "dataSource.required" "At least one data source is required."

        for i = 0 to widget.DataSources.Length - 1 do
            WidgetStudioValidatorImpl.validateDataSource widget.DataSources.[i] i apimBindingIds issues

        if widget.ApimBindings.Length = 0 then
            error "$.widget.apimBindings" "apimBinding.required" "At least one APIM operation binding is required."

        for i = 0 to widget.ApimBindings.Length - 1 do
            WidgetStudioValidatorImpl.validateApimBinding widget.ApimBindings.[i] i issues

        for i = 0 to widget.AcpActions.Length - 1 do
            WidgetStudioValidatorImpl.validateAcpAction widget.AcpActions.[i] i dataSourceIds issues

        WidgetStudioValidatorImpl.validateRenderSchema widget.Render dataSourceIds issues
        WidgetStudioValidatorImpl.validateRefreshCadence widget.RefreshCadence issues
        WidgetStudioValidatorImpl.validateCapabilities project dataSourceIds acpActionIds apimBindingIds issues
        WidgetStudioValidatorImpl.validateExtensions project.Extensions project.SchemaVersion "$.extensions" issues
        WidgetStudioValidatorImpl.validatePackage project.Package project.Widget.Id issues

        { Issues = issues.ToArray() }
