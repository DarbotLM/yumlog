namespace Paperboy.Desktop.Cards

open System
open System.Collections.Generic
open System.IO
open System.Text.Json

[<CLIMutable>]
type AgentCardDefinition =
    { Id: string
      Title: string
      Role: string
      Description: string
      Inputs: string array
      Outputs: string array
      Actions: string array
      LiveTileState: string }

[<CLIMutable>]
type FoundryLocalModelCard =
    { Alias: string
      Title: string
      Description: string
      Capabilities: string array
      DeliveryGuidance: string
      Task: string
      Device: string
      FileSize: string
      License: string
      ModelId: string
      SemanticLinks: string array }

[<Sealed>]
type AgentCardCatalog private (cards: IReadOnlyList<AgentCardDefinition>) =
    static let jsonOptions =
        JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true)

    static let defaultCatalog =
        AgentCardCatalog(
            [|
                { Id = "paperboy.payload"
                  Title = "Payload"
                  Role = "source-picker"
                  Description = "Collects files and folders for a tossable bundle."
                  Inputs = [| "fileDrop"; "filePicker"; "folderPicker" |]
                  Outputs = [| "sourcePaths[]" |]
                  Actions = [| "addFiles"; "addFolder"; "removeSelected"; "clear" |]
                  LiveTileState = "empty|ready|changed" }
                { Id = "paperboy.bundle"
                  Title = "Bundle"
                  Role = "bundle-builder"
                  Description = "Configures compression, destination, and bundle creation."
                  Inputs = [| "sourcePaths[]"; "outputPath"; "compressionLevel"; "includeHidden"; "overwrite" |]
                  Outputs = [| "bundlePath"; "manifest"; "compressionRatio" |]
                  Actions = [| "pack"; "inspect"; "unpack"; "toss" |]
                  LiveTileState = "idle|packing|packed|error" }
                { Id = "paperboy.mcp"
                  Title = "MCP Bridge"
                  Role = "tool-surface"
                  Description = "Exposes Paperboy bundle, resources, prompts, and ACP capability metadata as agent-callable MCP surfaces."
                  Inputs = [| "jsonRpc"; "toolName"; "arguments" |]
                  Outputs = [| "toolResult"; "manifest"; "agentCardCatalog"; "resources"; "prompts"; "acpCapabilityMetadata" |]
                  Actions = [| "initialize"; "tools/list"; "tools/call"; "resources/list"; "resources/read"; "prompts/list"; "prompts/get" |]
                  LiveTileState = "offline|stdio-ready|serving" }
                { Id = "paperboy.foundryLocal"
                  Title = "Foundry Local"
                  Role = "offline-metadata-pipeline"
                  Description = "Classifies and tags image, video, audio, and document payloads with an offline Foundry Local model endpoint."
                  Inputs = [| "endpoint"; "model"; "sourcePaths[]"; "includeImageContent"; "sampleVideoFrames" |]
                  Outputs = [| "metadataJson"; "tags"; "classifications"; "summaries" |]
                  Actions = [| "analyze"; "writeSidecar"; "bundleMetadata" |]
                  LiveTileState = "offline|ready|analyzing|tagged|error" }
                { Id = "paperboy.modelCards"
                  Title = "Foundry Local Model Cards"
                  Role = "model-delivery-layer"
                  Description = "Displays language-model delivery cards that Paperboy can bundle and toss for offline Foundry Local workflows."
                  Inputs = [| "modelAlias"; "modelRole"; "endpoint"; "deliveryProfile"; "device" |]
                  Outputs = [| "modelCardJson"; "recommendedBundle"; "mcpToolHints"; "cacheState" |]
                  Actions = [| "showModels"; "downloadModel"; "loadModel"; "modelInfo"; "exportModelCards"; "bundleModelCards"; "deliverModel" |]
                  LiveTileState = "catalog|selected|bundled|delivered" }
                { Id = "paperboy.apim"
                  Title = "APIM Surface"
                  Role = "apim-control-plane"
                  Description = "Maps Paperboy MCP, Foundry Local, OCR, and ACP resources into local APIM route contracts."
                  Inputs = [| "localEndpoint"; "foundryEndpoint"; "ocrBridge"; "mcpCommand" |]
                  Outputs = [| "routeManifestJson"; "serviceStatus"; "validationReport" |]
                  Actions = [| "showApimSurface"; "validateApimSurface"; "checkLocalEndpoint"; "checkFoundryHealth"; "checkOcrReadiness"; "copyRouteManifest" |]
                  LiveTileState = "design|configured|validating|ready|gap" }
                { Id = "paperboy.livetile"
                  Title = "Live Tile"
                  Role = "a2a-card"
                  Description = "Composable UI card schema for A2A interactive surfaces."
                  Inputs = [| "cardId"; "state"; "actions" |]
                  Outputs = [| "cardJson"; "tileState"; "nextActions" |]
                  Actions = [| "render"; "exportCards"; "copySchema" |]
                  LiveTileState = "draft|active|shared" }
                { Id = "paperboy.extensions"
                  Title = "Extensions"
                  Role = "capability-registry"
                  Description = "Discovers *.extension.json capability packages for apps, agents, tools, skills, workflows, connectors, plugins, and MCP/API bridges, and indexes them next to Paperboy's built-in tools."
                  Inputs = [| "extensionRoots[]"; "capabilityId"; "arguments"; "invocationPolicy" |]
                  Outputs = [| "capabilityIndexJson"; "extensionManifests"; "extensionCards"; "invocationResult"; "diagnostics" |]
                  Actions = [| "discover"; "refresh"; "listCapabilities"; "describeExtension"; "invokeCapability"; "copyCapabilityIndex" |]
                  LiveTileState = "empty|discovered|blocked|invoked|error" }
            |]
        )

    static let foundryModelCards : IReadOnlyList<FoundryLocalModelCard> =
        [|
            { Alias = "qwen2.5-0.5b"
              Title = "Fast language model"
              Description = "Compact chat, lightweight metadata summaries, routing labels, and smoke-test prompts."
              Capabilities = [| "chat"; "classification"; "metadata"; "routing" |]
              DeliveryGuidance = "Use for quick bundle descriptions and offline delivery notes."
              Task = "chat, tools"
              Device = "GPU"
              FileSize = "0.52 GB"
              License = "apache-2.0"
              ModelId = "qwen2.5-0.5b-instruct-cuda-gpu:4"
              SemanticLinks = [| "paperboy.bundle"; "paperboy.foundryLocal"; "paperboy.mcp" |] }
            { Alias = "qwen3.5-0.8b"
              Title = "Vision-capable responses model"
              Description = "Image understanding, video-frame classification, screenshot summaries, and visual asset tags."
              Capabilities = [| "vision"; "image"; "video-frame"; "classification" |]
              DeliveryGuidance = "Use with Paperboy's Foundry Local image/video metadata pipeline."
              Task = "vision-language-chat, tools"
              Device = "GPU"
              FileSize = "1.32 GB"
              License = "apache-2.0"
              ModelId = "qwen3.5-0.8b-cuda-gpu:2"
              SemanticLinks = [| "paperboy.foundryLocal"; "paperboy.livetile"; "paperboy.bundle" |] }
            { Alias = "phi-3.5-mini"
              Title = "General local reasoning model"
              Description = "Document summarization, bundle manifests, policy notes, and concise agent instructions."
              Capabilities = [| "chat"; "summary"; "reasoning"; "documents" |]
              DeliveryGuidance = "Use for rich sidecar metadata over text-heavy bundles."
              Task = "chat"
              Device = "GPU"
              FileSize = "2.13 GB"
              License = "MIT"
              ModelId = "Phi-3.5-mini-instruct-cuda-gpu:2"
              SemanticLinks = [| "paperboy.bundle"; "paperboy.cards"; "paperboy.mcp" |] }
            { Alias = "whisper-tiny"
              Title = "Audio transcription model"
              Description = "Fast speech-to-text for lightweight audio clips before bundle tagging."
              Capabilities = [| "audio"; "transcription"; "speech" |]
              DeliveryGuidance = "Use externally or through a future audio-native Paperboy pipeline."
              Task = "automatic-speech-recognition"
              Device = "GPU"
              FileSize = "0.08 GB"
              License = "apache-2.0"
              ModelId = "openai-whisper-tiny-cuda-gpu:3"
              SemanticLinks = [| "paperboy.foundryLocal"; "paperboy.bundle" |] }
            { Alias = "qwen3-0.6b"
              Title = "Tiny language/tool model"
              Description = "Very small chat/tool model for semantic linking hints, cache probes, and lightweight delivery tests."
              Capabilities = [| "chat"; "tools"; "semantic-links" |]
              DeliveryGuidance = "Use for semantic-linking sidecars and fast local PMM smoke tests."
              Task = "chat, tools"
              Device = "GPU"
              FileSize = "0.48 GB"
              License = "apache-2.0"
              ModelId = "qwen3-0.6b-cuda-gpu:2"
              SemanticLinks = [| "paperboy.modelCards"; "paperboy.livetile"; "paperboy.mcp" |] }
        |]

    member _.Cards = cards

    static member Default = defaultCatalog

    member this.WithAdditionalCards(additionalCards: seq<AgentCardDefinition>) =
        if isNull (box additionalCards) then
            raise (ArgumentNullException("additionalCards"))

        let merged = ResizeArray<AgentCardDefinition>(this.Cards)
        let seen = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        for card in merged do
            if not (isNull (box card)) && not (String.IsNullOrWhiteSpace(card.Id)) then
                seen.Add(card.Id) |> ignore

        for card in additionalCards do
            if not (isNull (box card))
               && not (String.IsNullOrWhiteSpace(card.Id))
               && seen.Add(card.Id) then
                merged.Add(card)

        if merged.Count = this.Cards.Count then
            this
        else
            AgentCardCatalog(merged.ToArray())

    member this.ToJson() =
        JsonSerializer.Serialize(this.Cards, jsonOptions)

    member _.FoundryModelCards = foundryModelCards

    member this.FoundryModelCardsJson() =
        JsonSerializer.Serialize(this.FoundryModelCards, jsonOptions)

    member _.VideoSchemaJson
        with get () =
            let path =
                Path.Combine(
                    AppContext.BaseDirectory,
                    "Assets",
                    "AgentCards",
                    "paperboy.video-agent-card.schema.json"
                )

            if not (File.Exists(path)) then
                raise (FileNotFoundException("Paperboy video Agent Card schema was not found.", path))

            File.ReadAllText(path)

    member _.SchemaJson =
        """
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "$id": "https://darbotlabs.github.io/yumlog/paperboy-agent-card.schema.json",
      "title": "Paperboy Agent Card",
      "type": "object",
      "required": ["id", "title", "role", "containerType", "description", "inputs", "outputs", "actions", "liveTileState"],
      "properties": {
        "id": { "type": "string", "pattern": "^paperboy\\.[a-z0-9.-]+$" },
        "title": { "type": "string" },
        "role": { "type": "string" },
        "containerType": { "const": "paperboy-card-container" },
        "description": { "type": "string" },
        "inputs": { "type": "array", "items": { "type": "string" } },
        "outputs": { "type": "array", "items": { "type": "string" } },
        "actions": { "type": "array", "items": { "type": "string" } },
        "liveTileState": { "type": "string" }
      }
    }
    """
