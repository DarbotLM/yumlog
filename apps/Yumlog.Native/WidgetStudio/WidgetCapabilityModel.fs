namespace Yumlog.WidgetStudio.Domain

open System
open System.Collections.Generic

[<AbstractClass; Sealed>]
type WidgetCapabilityContract =
    static let kinds =
        HashSet<string>(
            [| "tool"; "skill"; "workflow"; "connector"; "plugin"; "extension"; "mcpServer"; "apiSurface"; "continuousAi" |],
            StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    static let transports =
        HashSet<string>(
            [| "inProcess"; "stdio"; "http"; "mcp"; "acp"; "apim"; "event"; "file" |],
            StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    static let stabilities =
        HashSet<string>(
            [| "experimental"; "preview"; "stable"; "deprecated" |],
            StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    static let activationModes =
        HashSet<string>(
            [| "manual"; "onLoad"; "interval"; "event"; "continuous" |],
            StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    static let remoteTransports =
        HashSet<string>(
            [| "http"; "mcp"; "acp"; "apim" |],
            StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    static let schemaBearingKinds =
        HashSet<string>(
            [| "tool"; "skill"; "workflow"; "mcpServer"; "apiSurface"; "continuousAi" |],
            StringComparer.OrdinalIgnoreCase)
        :> IReadOnlySet<string>

    static member ContractSchemaId = "https://darbotlabs.github.io/yumlog/widget-studio.capability.schema.json"
    static member ContractSchemaFileName = "widget-studio.capability.schema.json"
    static member ContractSchemaUri = "urn:yumlog:widget:capability:v1"
    static member IndexSchemaUri = "urn:yumlog:widget:capability-index:v1"
    static member CurrentContractVersion = "1.0"
    static member SupportedContractMajor = 1
    static member VendorPrefix = "x-"
    static member Kinds = kinds
    static member Transports = transports
    static member Stabilities = stabilities
    static member ActivationModes = activationModes
    static member RemoteTransports = remoteTransports
    static member SchemaBearingKinds = schemaBearingKinds

    static member IsVendorExtension(value: string) =
        not (String.IsNullOrWhiteSpace(value))
        && value.StartsWith(WidgetCapabilityContract.VendorPrefix, StringComparison.OrdinalIgnoreCase)

    static member TryParseContractVersion(value: string, major: byref<int>, minor: byref<int>) =
        major <- 0
        minor <- 0

        if String.IsNullOrWhiteSpace(value) then
            false
        else
            let segments = value.Split('.')
            if segments.Length < 2 || segments.Length > 3 then
                false
            elif not (Int32.TryParse(segments.[0], &major)) || not (Int32.TryParse(segments.[1], &minor)) || major < 0 || minor < 0 then
                false
            elif segments.Length <> 3 then
                true
            else
                let mutable patch = 0
                Int32.TryParse(segments.[2], &patch) && patch >= 0
