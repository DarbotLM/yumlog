namespace Paperboy.Desktop.Capabilities

open System
open System.Collections.Generic
open System.Text.Json
open System.Text.Json.Serialization
open Paperboy.Desktop.Cards

[<AbstractClass; Sealed>]
type PaperboyExtensionKinds private () =
    static member App = "app"
    static member Agent = "agent"
    static member Tool = "tool"
    static member Skill = "skill"
    static member Workflow = "workflow"
    static member Connector = "connector"
    static member Plugin = "plugin"
    static member Extension = "extension"
    static member Mcp = "mcp"
    static member Api = "api"

    static member Known =
        [|
            PaperboyExtensionKinds.App
            PaperboyExtensionKinds.Agent
            PaperboyExtensionKinds.Tool
            PaperboyExtensionKinds.Skill
            PaperboyExtensionKinds.Workflow
            PaperboyExtensionKinds.Connector
            PaperboyExtensionKinds.Plugin
            PaperboyExtensionKinds.Extension
            PaperboyExtensionKinds.Mcp
            PaperboyExtensionKinds.Api
        |]

[<AbstractClass; Sealed>]
type PaperboyCapabilityKinds private () =
    static member Tool = "tool"
    static member Skill = "skill"
    static member Workflow = "workflow"
    static member Agent = "agent"
    static member Connector = "connector"
    static member Resource = "resource"
    static member Prompt = "prompt"
    static member Api = "api"

    static member Known =
        [|
            PaperboyCapabilityKinds.Tool
            PaperboyCapabilityKinds.Skill
            PaperboyCapabilityKinds.Workflow
            PaperboyCapabilityKinds.Agent
            PaperboyCapabilityKinds.Connector
            PaperboyCapabilityKinds.Resource
            PaperboyCapabilityKinds.Prompt
            PaperboyCapabilityKinds.Api
        |]

[<AbstractClass; Sealed>]
type PaperboyCapabilityTransports private () =
    static member BuiltIn = "builtin"
    static member Process = "process"
    static member Http = "http"
    static member McpStdio = "mcp-stdio"
    static member Manual = "manual"

    static member Known =
        [|
            PaperboyCapabilityTransports.BuiltIn
            PaperboyCapabilityTransports.Process
            PaperboyCapabilityTransports.Http
            PaperboyCapabilityTransports.McpStdio
            PaperboyCapabilityTransports.Manual
        |]

    static member IsInvocable(transport: string) =
        String.Equals(transport, PaperboyCapabilityTransports.Process, StringComparison.OrdinalIgnoreCase)
        || String.Equals(transport, PaperboyCapabilityTransports.Http, StringComparison.OrdinalIgnoreCase)

[<AbstractClass; Sealed>]
type PaperboyExtensionTrust private () =
    static member App = "app"
    static member External = "external"

[<CLIMutable>]
type PaperboyExtensionRequirements =
    { Paperboy: string | null
      Services: string array
      Models: string array }

[<CLIMutable>]
type PaperboyExtensionResource =
    { Uri: string
      Name: string
      MimeType: string
      Path: string | null
      Description: string }

[<CLIMutable>]
type PaperboyCapabilityDescriptor =
    { Id: string
      Kind: string
      Title: string
      Description: string
      Transport: string
      Command: string | null
      Args: string array
      WorkingDirectory: string | null
      Url: string | null
      Method: string | null
      Headers: Dictionary<string, string>
      TimeoutSeconds: int
      [<JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)>]
      InputSchema: Nullable<JsonElement>
      Tags: string array
      Cards: string array }

[<CLIMutable>]
type PaperboyExtensionManifest =
    { SchemaVersion: string
      Id: string
      Name: string
      Version: string
      Kind: string
      Publisher: string
      Description: string
      Enabled: bool
      Homepage: string | null
      Tags: string array
      Capabilities: PaperboyCapabilityDescriptor array
      Cards: AgentCardDefinition array
      Resources: PaperboyExtensionResource array
      Requires: PaperboyExtensionRequirements | null }
    static member CurrentSchemaVersion = "1.0"
    static member SchemaUri = "https://darbotlabs.github.io/yumlog/paperboy-extension.schema.json"

[<CLIMutable>]
type PaperboyExtensionSummary =
    { Id: string
      Name: string
      Version: string
      Kind: string
      Publisher: string
      Description: string
      Enabled: bool
      Trust: string
      InvocationAllowed: bool
      ManifestPath: string
      Root: string
      Tags: string array
      CapabilityIds: string array
      CardIds: string array
      Resources: PaperboyExtensionResource array
      Requires: PaperboyExtensionRequirements | null }

[<CLIMutable>]
type PaperboyCapabilityEntry =
    { Id: string
      Kind: string
      Title: string
      Description: string
      Transport: string
      Source: string
      ExtensionId: string
      Trust: string
      Invocable: bool
      InvocationNote: string
      Tags: string array
      Cards: string array
      [<JsonIgnore>]
      Descriptor: PaperboyCapabilityDescriptor | null
      [<JsonIgnore>]
      ManifestDirectory: string }

[<CLIMutable>]
type PaperboyCapabilityDiagnostic =
    { Path: string
      Severity: string
      Message: string }

[<CLIMutable>]
type PaperboyBuiltInTool =
    { Name: string
      Description: string }

[<CLIMutable>]
type PaperboyCapabilityPolicy =
    { AllowExternalInvocation: bool
      AllowExternalInvocationVariable: string
      RootsVariable: string
      Notes: string }

[<AbstractClass; Sealed>]
type PaperboyCapabilityEnvironment private () =
    static member RootsVariable = "PAPERBOY_EXTENSIONS_PATH"
    static member AllowInvokeVariable = "PAPERBOY_EXTENSIONS_ALLOW_INVOKE"

[<CLIMutable>]
type PaperboyCapabilityIndex =
    { SchemaVersion: string
      Schema: string
      GeneratedAtUtc: DateTimeOffset
      Roots: string array
      Policy: PaperboyCapabilityPolicy
      Extensions: PaperboyExtensionSummary array
      Capabilities: PaperboyCapabilityEntry array
      ExtensionCards: AgentCardDefinition array
      Diagnostics: PaperboyCapabilityDiagnostic array }

[<CLIMutable>]
type PaperboyCapabilityInvocationResult =
    { CapabilityId: string
      ExtensionId: string
      Transport: string
      Success: bool
      ExitCode: Nullable<int>
      StatusCode: Nullable<int>
      Output: string
      Error: string
      DurationMs: float
      Command: string | null
      Url: string | null }

module PaperboyBuiltInToolSource =
    let Descriptors : IReadOnlyList<PaperboyBuiltInTool> =
        [|
            { Name = "paperboy.bundle.pack"
              Description = "Pack files/folders into a manifest-backed .paperboy.zip bundle. Required: sourcePaths, outputPath. Optional: compressionLevel, includeHidden, overwrite, tossTo." }
            { Name = "paperboy.bundle.inspect"
              Description = "Read a Paperboy bundle manifest. Required: bundlePath." }
            { Name = "paperboy.bundle.verify"
              Description = "Recompute all payload SHA-256 hashes and lengths against the manifest; check verified and errors. Required: bundlePath." }
            { Name = "paperboy.bundle.unpack"
              Description = "Expand a Paperboy bundle. Required: bundlePath, destination. Optional: overwrite." }
            { Name = "paperboy.bundle.toss"
              Description = "Copy a Paperboy bundle to a destination. Required: bundlePath, destination. Optional: overwrite." }
            { Name = "paperboy.foundryLocal.analyze"
              Description = "Analyze media/documents with a local Foundry endpoint and return tags/classifications. Required: sourcePaths, model. Optional: endpoint, includeImageContent, sampleVideoFrames, maxImageBytes, outputDirectory." }
            { Name = "paperboy.foundryLocal.modelCards"
              Description = "Return Foundry Local model delivery cards for Paperboy bundles." }
            { Name = "paperboy.pmm.info"
              Description = "Read Foundry Local model information via Paperboy Model Manager. Required: model. Optional: cliPath, device." }
            { Name = "paperboy.pmm.download"
              Description = "Download a Foundry Local model to the local cache. Required: model. Optional: cliPath, device." }
            { Name = "paperboy.pmm.load"
              Description = "Load a Foundry Local model into the local service. Required: model. Optional: cliPath, device." }
            { Name = "paperboy.pmm.cacheList"
              Description = "List Foundry Local cached models. Optional: cliPath, device." }
            { Name = "paperboy.pmm.run"
              Description = "Run a short prompt against a Foundry Local model. Required: model. Optional: prompt, cliPath, device." }
            { Name = "paperboy.cards.list"
              Description = "Return composable Paperboy agent cards for A2A/livetile UIs. Optional: includeExtensions." }
            { Name = "paperboy.cards.schema"
              Description = "Return the Paperboy agent-card JSON schema." }
            { Name = "paperboy.cards.videoSchema"
              Description = "Return the full Paperboy adaptive video Agent Card and 4:3 flip-card shell schema." }
            { Name = "paperboy.capabilities.list"
              Description = "Enumerate Paperboy's capability index: built-in MCP tools plus capabilities contributed by discovered extensions, connectors, skills, and workflows. Optional: kind, tag, includeBuiltIn, refresh." }
            { Name = "paperboy.extensions.list"
              Description = "List discovered Paperboy extension packages, discovery roots, invocation policy, and manifest diagnostics. Optional: refresh." }
            { Name = "paperboy.extensions.describe"
              Description = "Describe one discovered extension package with its capabilities and contributed agent cards. Required: id." }
            { Name = "paperboy.extensions.invoke"
              Description = "Invoke an extension capability that declares a process or http transport. Required: capabilityId. Optional: arguments, timeoutSeconds." }
        |]
        :> IReadOnlyList<PaperboyBuiltInTool>
