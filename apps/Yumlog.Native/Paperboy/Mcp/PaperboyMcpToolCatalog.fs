namespace Paperboy.Desktop.Mcp

open System
open System.Collections.Generic
open System.Text.Json.Nodes
open Paperboy.Desktop.Capabilities

module internal PaperboyMcpToolCatalog =
    let ReadOnlyHttpToolNames =
        HashSet<string>(
            [| "paperboy.bundle.inspect"
               "paperboy.bundle.verify"
               "paperboy.foundryLocal.analyze"
               "paperboy.foundryLocal.modelCards"
               "paperboy.cards.list"
               "paperboy.cards.schema"
               "paperboy.cards.videoSchema"
               "paperboy.capabilities.list"
               "paperboy.extensions.list"
               "paperboy.extensions.describe" |],
            StringComparer.Ordinal
        )

    let private catalogJson =
        """[
  {
    "name":"paperboy.bundle.pack",
    "description":"Pack files/folders into a manifest-backed .paperboy.zip bundle. Required: sourcePaths, outputPath. Optional: compressionLevel, includeHidden, overwrite, tossTo.",
    "inputSchema":{
      "type":"object",
      "properties":{
        "sourcePaths":{"type":"array","description":"Files or folders to include.","items":{"type":"string"},"minItems":1},
        "outputPath":{"type":"string","description":"Destination .paperboy.zip path."},
        "compressionLevel":{"type":"string","enum":["Fastest","Optimal","SmallestSize","NoCompression"]},
        "includeHidden":{"type":"boolean","description":"Include hidden files and directories."},
        "overwrite":{"type":"boolean","description":"Overwrite an existing output bundle."},
        "tossTo":{"type":"string","description":"Optional destination folder to copy the bundle after packing."}
      },
      "required":["sourcePaths","outputPath"],
      "additionalProperties":false
    }
  },
  {
    "name":"paperboy.bundle.inspect",
    "description":"Read a Paperboy bundle manifest. Required: bundlePath.",
    "inputSchema":{"type":"object","properties":{"bundlePath":{"type":"string","description":"Path to a .paperboy.zip bundle."}},"required":["bundlePath"],"additionalProperties":false}
  },
  {
    "name":"paperboy.bundle.verify",
    "description":"Recompute all payload SHA-256 hashes and lengths against the manifest; check verified and errors. Required: bundlePath.",
    "inputSchema":{"type":"object","properties":{"bundlePath":{"type":"string","description":"Path to a .paperboy.zip bundle."}},"required":["bundlePath"],"additionalProperties":false}
  },
  {
    "name":"paperboy.bundle.unpack",
    "description":"Expand a Paperboy bundle. Required: bundlePath, destination. Optional: overwrite.",
    "inputSchema":{"type":"object","properties":{"bundlePath":{"type":"string","description":"Path to a .paperboy.zip bundle."},"destination":{"type":"string","description":"Destination directory."},"overwrite":{"type":"boolean","description":"Overwrite files in the destination."}},"required":["bundlePath","destination"],"additionalProperties":false}
  },
  {
    "name":"paperboy.bundle.toss",
    "description":"Copy a Paperboy bundle to a destination. Required: bundlePath, destination. Optional: overwrite.",
    "inputSchema":{"type":"object","properties":{"bundlePath":{"type":"string","description":"Path to a .paperboy.zip bundle."},"destination":{"type":"string","description":"Destination directory."},"overwrite":{"type":"boolean","description":"Overwrite existing bundle at destination."}},"required":["bundlePath","destination"],"additionalProperties":false}
  },
  {
    "name":"paperboy.foundryLocal.analyze",
    "description":"Analyze media/documents with a local Foundry endpoint and return tags/classifications. Required: sourcePaths, model. Optional: endpoint, includeImageContent, sampleVideoFrames, maxImageBytes, outputDirectory.",
    "inputSchema":{
      "type":"object",
      "properties":{
        "sourcePaths":{"type":"array","description":"Files or folders to analyze.","items":{"type":"string"},"minItems":1},
        "model":{"type":"string","description":"Foundry Local model name."},
        "endpoint":{"type":"string","description":"Foundry Local OpenAI-compatible endpoint. Defaults to http://127.0.0.1:52495/v1."},
        "includeImageContent":{"type":"boolean","description":"Send image bytes for supported image files."},
        "sampleVideoFrames":{"type":"boolean","description":"Sample a video frame with FFmpeg for video files."},
        "maxImageBytes":{"type":"integer","description":"Maximum image byte size sent inline.","minimum":1},
        "outputDirectory":{"type":"string","description":"Optional directory for the generated metadata sidecar."}
      },
      "required":["sourcePaths","model"],
      "additionalProperties":false
    }
  },
  {
    "name":"paperboy.foundryLocal.modelCards",
    "description":"Return Foundry Local model delivery cards for Paperboy bundles.",
    "inputSchema":{"type":"object","properties":{},"required":[],"additionalProperties":false}
  },
  {
    "name":"paperboy.pmm.info",
    "description":"Read Foundry Local model information via Paperboy Model Manager. Required: model. Optional: cliPath, device.",
    "inputSchema":{"type":"object","properties":{"model":{"type":"string","description":"Foundry Local model name."},"cliPath":{"type":"string","description":"Foundry CLI path."},"device":{"type":"string","description":"Target device."}},"required":["model"],"additionalProperties":false}
  },
  {
    "name":"paperboy.pmm.download",
    "description":"Download a Foundry Local model to the local cache. Required: model. Optional: cliPath, device.",
    "inputSchema":{"type":"object","properties":{"model":{"type":"string","description":"Foundry Local model name."},"cliPath":{"type":"string","description":"Foundry CLI path."},"device":{"type":"string","description":"Target device."}},"required":["model"],"additionalProperties":false}
  },
  {
    "name":"paperboy.pmm.load",
    "description":"Load a Foundry Local model into the local service. Required: model. Optional: cliPath, device.",
    "inputSchema":{"type":"object","properties":{"model":{"type":"string","description":"Foundry Local model name."},"cliPath":{"type":"string","description":"Foundry CLI path."},"device":{"type":"string","description":"Target device."}},"required":["model"],"additionalProperties":false}
  },
  {
    "name":"paperboy.pmm.cacheList",
    "description":"List Foundry Local cached models. Optional: cliPath, device.",
    "inputSchema":{"type":"object","properties":{"cliPath":{"type":"string","description":"Foundry CLI path."},"device":{"type":"string","description":"Target device."}},"required":[],"additionalProperties":false}
  },
  {
    "name":"paperboy.pmm.run",
    "description":"Run a short prompt against a Foundry Local model. Required: model. Optional: prompt, cliPath, device.",
    "inputSchema":{"type":"object","properties":{"model":{"type":"string","description":"Foundry Local model name."},"prompt":{"type":"string","description":"Prompt text."},"cliPath":{"type":"string","description":"Foundry CLI path."},"device":{"type":"string","description":"Target device."}},"required":["model"],"additionalProperties":false}
  },
  {
    "name":"paperboy.cards.list",
    "description":"Return composable Paperboy agent cards for A2A/livetile UIs. Optional: includeExtensions.",
    "inputSchema":{"type":"object","properties":{"includeExtensions":{"type":"boolean","description":"Merge agent cards contributed by discovered Paperboy extensions."}},"required":[],"additionalProperties":false}
  },
  {
    "name":"paperboy.cards.schema",
    "description":"Return the Paperboy agent-card JSON schema.",
    "inputSchema":{"type":"object","properties":{},"required":[],"additionalProperties":false}
  },
  {
    "name":"paperboy.cards.videoSchema",
    "description":"Return the full Paperboy adaptive video Agent Card and 4:3 flip-card shell schema.",
    "inputSchema":{"type":"object","properties":{},"required":[],"additionalProperties":false}
  },
  {
    "name":"paperboy.capabilities.list",
    "description":"Enumerate Paperboy's capability index: built-in MCP tools plus capabilities contributed by discovered extensions, connectors, skills, and workflows. Optional: kind, tag, includeBuiltIn, refresh.",
    "inputSchema":{"type":"object","properties":{"kind":{"type":"string","enum":["tool","skill","workflow","agent","connector","resource","prompt","api"]},"tag":{"type":"string","description":"Filter capabilities that declare this tag."},"includeBuiltIn":{"type":"boolean","description":"Include Paperboy's own MCP tools. Defaults to true."},"refresh":{"type":"boolean","description":"Re-scan the extension roots before answering."}},"required":[],"additionalProperties":false}
  },
  {
    "name":"paperboy.extensions.list",
    "description":"List discovered Paperboy extension packages, discovery roots, invocation policy, and manifest diagnostics. Optional: refresh.",
    "inputSchema":{"type":"object","properties":{"refresh":{"type":"boolean","description":"Re-scan the extension roots before answering."}},"required":[],"additionalProperties":false}
  },
  {
    "name":"paperboy.extensions.describe",
    "description":"Describe one discovered extension package with its capabilities and contributed agent cards. Required: id.",
    "inputSchema":{"type":"object","properties":{"id":{"type":"string","description":"Extension manifest id."}},"required":["id"],"additionalProperties":false}
  },
  {
    "name":"paperboy.extensions.invoke",
    "description":"Invoke an extension capability that declares a process or http transport. Required: capabilityId. Optional: arguments, timeoutSeconds.",
    "inputSchema":{"type":"object","properties":{"capabilityId":{"type":"string","description":"Capability id from paperboy.capabilities.list."},"arguments":{"type":"object","description":"Values substituted into {{token}} placeholders and sent as the HTTP JSON body.","additionalProperties":true},"timeoutSeconds":{"type":"integer","description":"Override the capability timeout, 1-900 seconds.","minimum":1}},"required":["capabilityId"],"additionalProperties":false}
  }
]"""

    let stringNode (value: string) =
        JsonValue.Create(value) :> JsonNode

    let private RequireObject(node: JsonNode | null, description: string) : JsonObject =
        match node with
        | :? JsonObject as value -> value
        | _ -> invalidOp $"Paperboy tool catalog {description} must be an object."

    let private RequireString(node: JsonObject, property: string) =
        match node.[property] with
        | :? JsonValue as value -> value.GetValue<string>()
        | _ -> invalidOp $"Paperboy tool catalog property '{property}' must be a string."

    let private CatalogArray() =
        match JsonNode.Parse(catalogJson) with
        | :? JsonArray as tools -> tools
        | _ -> invalidOp "Paperboy tool catalog must be a JSON array."

    let ToolList(readOnlyHttp: bool) : JsonArray =
        let tools = CatalogArray()

        if not readOnlyHttp then
            tools
        else
            let readOnly = JsonArray()

            for tool in tools do
                let item = RequireObject(tool, "tool")
                let name = RequireString(item, "name")

                if ReadOnlyHttpToolNames.Contains(name) then
                    let clone = item.DeepClone().AsObject()

                    if name = "paperboy.foundryLocal.analyze" then
                        let inputSchema = RequireObject(clone.["inputSchema"], "inputSchema")
                        let properties = RequireObject(inputSchema.["properties"], "properties")
                        properties.Remove("outputDirectory") |> ignore

                        clone.["description"] <-
                            JsonValue.Create(
                                "Analyze allowlisted local media/documents with Foundry Local and return tags/classifications without writing sidecar files."
                            )

                    readOnly.Add(clone)

            readOnly

    let BuiltInToolDescriptors() : IReadOnlyList<PaperboyBuiltInTool> =
        ToolList(false)
        |> Seq.map (fun node -> RequireObject(node, "tool"))
        |> Seq.map (fun tool ->
            { Name = RequireString(tool, "name")
              Description = RequireString(tool, "description") })
        |> Seq.toArray
        :> IReadOnlyList<PaperboyBuiltInTool>
