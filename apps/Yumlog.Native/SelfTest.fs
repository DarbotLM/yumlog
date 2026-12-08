namespace Yumlog.Native

open System
open System.IO
open Yumlog.Native.Mdkg

/// Runnable verification for the parts of the native pipeline that do not need
/// a GPU or a capture session. Invoked by `Yumlog.Native selftest`.
module NativeSelfTest =

    type SelfTestCase =
        { Name: string
          Passed: bool
          Detail: string }

    [<CLIMutable>]
    type SelfTestReport =
        { Passed: bool
          PassedCount: int
          FailedCount: int
          Cases: SelfTestCase array }

    let private check name passed detail =
        { Name = name; Passed = passed; Detail = detail }

    let private node id label pts =
        { Id = id
          Kind = "ui-element"
          Label = label
          Confidence = 0.9
          HasBounds = false
          Bounds =
            { TopLeft = { X = 0.0; Y = 0.0 }
              TopRight = { X = 0.0; Y = 0.0 }
              BottomRight = { X = 0.0; Y = 0.0 }
              BottomLeft = { X = 0.0; Y = 0.0 } }
          FirstPtsTicks = pts
          LastPtsTicks = pts
          Attributes = Array.empty }

    let private edge id source target pts =
        { Id = id
          Kind = "contains"
          SourceNodeId = source
          TargetNodeId = target
          Confidence = 0.8
          FirstPtsTicks = pts
          LastPtsTicks = pts
          Attributes = Array.empty }

    let private emptyDelta =
        { AddNodes = Array.empty
          UpdateNodes = Array.empty
          RemoveNodeIds = Array.empty
          AddEdges = Array.empty
          UpdateEdges = Array.empty
          RemoveEdgeIds = Array.empty }

    /// Writes a small .mdkg with timing plus a semantic-graph keyframe and two
    /// deltas, then reads it back and reconstructs the graph at three times.
    let private mdkgRoundTrip (sampleOut: string) =
        let path = Path.Combine(Path.GetTempPath(), $"yumlog-selftest-{Guid.NewGuid():N}.mdkg")
        let frameDuration = Mdkg.frameDurationTicksFromFps 30

        try
            let writer = Mdkg.``open`` path
            Mdkg.addDefaultLayers writer

            // Timing layer: 3 dense samples.
            for i in 0 .. 2 do
                let pts = int64 i * frameDuration

                let timing =
                    { Qpc = 1000L + int64 i
                      FrameIndex = i
                      Fps = 30
                      PtsTicks = pts
                      DurationTicks = frameDuration
                      GapFromPreviousTicks = 0L
                      IsDropped = false
                      DropCount = 0
                      Notes = "" }

                Mdkg.writeSample writer Mdkg.LayerId.Timing pts frameDuration Mdkg.MdkgSampleFlags.None (Mdkg.serializeJson timing)

            // Semantic graph: keyframe at t0 with 2 nodes + 1 edge.
            let keyFrame =
                { Qpc = 1000L
                  FrameIndex = 0
                  PtsTicks = 0L
                  DurationTicks = frameDuration
                  GraphId = "selftest-graph"
                  IsKeyFrame = true
                  KeyFrameNodes = [| node "n1" "Start" 0L; node "n2" "Menu" 0L |]
                  KeyFrameEdges = [| edge "e1" "n1" "n2" 0L |]
                  Delta = emptyDelta }

            Mdkg.writeSample
                writer
                Mdkg.LayerId.SemanticGraph
                0L
                frameDuration
                Mdkg.MdkgSampleFlags.KeyFrame
                (Mdkg.serializeJson keyFrame)

            // Delta at t1: add n3 + edge e2.
            let delta1 =
                { Qpc = 1001L
                  FrameIndex = 1
                  PtsTicks = frameDuration
                  DurationTicks = frameDuration
                  GraphId = "selftest-graph"
                  IsKeyFrame = false
                  KeyFrameNodes = Array.empty
                  KeyFrameEdges = Array.empty
                  Delta =
                    { emptyDelta with
                        AddNodes = [| node "n3" "Dialog" frameDuration |]
                        AddEdges = [| edge "e2" "n2" "n3" frameDuration |] } }

            Mdkg.writeSample
                writer
                Mdkg.LayerId.SemanticGraph
                frameDuration
                frameDuration
                Mdkg.MdkgSampleFlags.Delta
                (Mdkg.serializeJson delta1)

            // Delta at t2: remove n2, which must also prune edges e1 and e2.
            let delta2 =
                { delta1 with
                    FrameIndex = 2
                    PtsTicks = frameDuration * 2L
                    Delta = { emptyDelta with RemoveNodeIds = [| "n2" |] } }

            Mdkg.writeSample
                writer
                Mdkg.LayerId.SemanticGraph
                (frameDuration * 2L)
                frameDuration
                Mdkg.MdkgSampleFlags.Delta
                (Mdkg.serializeJson delta2)

            // OCR + UI affordance layers so the runbook has real observable content.
            let ocrLine text =
                { Text = text
                  Words =
                    [| { Text = text
                         Confidence = 0.95
                         BoundingBox =
                           { TopLeft = { X = 0.0; Y = 0.0 }
                             TopRight = { X = 10.0; Y = 0.0 }
                             BottomRight = { X = 10.0; Y = 5.0 }
                             BottomLeft = { X = 0.0; Y = 5.0 } } } |] }

            for i in 0 .. 1 do
                let pts = int64 i * frameDuration
                let text = if i = 0 then "Welcome to Yumlog" else "Open the Settings dialog"

                let ocrSample =
                    { Qpc = 1000L + int64 i
                      FrameIndex = i
                      PtsTicks = pts
                      DurationTicks = frameDuration
                      Ocr =
                        { Provider = "selftest"
                          IsAvailable = true
                          Message = ""
                          Text = text
                          Lines = [| ocrLine text |] } }

                Mdkg.writeSample writer Mdkg.LayerId.OcrText pts frameDuration Mdkg.MdkgSampleFlags.None (Mdkg.serializeJson ocrSample)

                let uiSample =
                    { Qpc = 1000L + int64 i
                      FrameIndex = i
                      PtsTicks = pts
                      DurationTicks = frameDuration
                      Hints =
                        [| { Kind = "button"
                             Label = (if i = 0 then "Start" else "Settings")
                             Confidence = 0.9
                             Bounds =
                               { TopLeft = { X = 0.0; Y = 0.0 }
                                 TopRight = { X = 10.0; Y = 0.0 }
                                 BottomRight = { X = 10.0; Y = 5.0 }
                                 BottomLeft = { X = 0.0; Y = 5.0 } } } |] }

                Mdkg.writeSample writer Mdkg.LayerId.UiAffordance pts frameDuration Mdkg.MdkgSampleFlags.None (Mdkg.serializeJson uiSample)

            Mdkg.close writer

            use reader = Mdkg.openReader path

            // 1. Layer table round-trip. This is the regression guard for the
            // writer/reader field-order defect.
            let layers = reader.Layers

            let layerOk =
                layers.Length = Mdkg.Registry.BuiltIn.Length
                && (Mdkg.Registry.BuiltIn
                    |> Array.forall (fun expected ->
                        layers
                        |> Array.exists (fun actual ->
                            actual.Id = expected.Id
                            && actual.Name = expected.Name
                            && actual.SchemaUri = expected.SchemaUri
                            && actual.Codec = expected.Codec
                            && actual.Flags = expected.Flags
                            && actual.Description = expected.Description)))

            let layerDetail =
                if layerOk then
                    $"{layers.Length} layer descriptors round-tripped with exact field fidelity"
                else
                    let dump =
                        layers
                        |> Array.map (fun l -> $"id={l.Id} name='{l.Name}' flags={l.Flags}")
                        |> String.concat "; "

                    $"layer table corrupted: {dump}"

            // 2. Header is exactly 128 bytes and the data offsets are sane.
            let header = reader.Header
            let fileLength = FileInfo(path).Length

            let headerOk =
                header.HeaderLength = 128u
                && header.MovieTimescale = uint64 Mdkg.MovieTimescale
                && header.LayerCount = uint32 layers.Length
                && int64 (header.DataOffset + header.DataLength) <= fileLength
                && int64 (header.LayerTableOffset + header.LayerTableLength) <= fileLength
                && int64 (header.SampleIndexOffset + header.SampleIndexLength) <= fileLength

            // 3. Timing samples round-trip with correct PTS ordering.
            let timingEntries = reader.ReadLayer(Mdkg.LayerId.Timing)

            let timingOk =
                timingEntries.Length = 3
                && (timingEntries
                    |> Array.mapi (fun i entry ->
                        let sample = reader.ReadTiming(entry)
                        sample.FrameIndex = i && sample.PtsTicks = int64 i * frameDuration)
                    |> Array.forall id)

            // 3b. Declared sample coverage must never overlap the next sample.
            // Regression guard for the native record path, which used to stamp every
            // timing sample with DurationTicks derived from --fps while WGC delivered
            // frames at the display refresh rate. That made
            // mdkg://timing@pts#/durationTicks claim 50ms of coverage when the next
            // sample began 16.7ms later, so a runbook proof contradicted the very PTS
            // it cited. Durations must be measured, not assumed.
            let coverageNoOverlap (samples: (int64 * int64) array) =
                samples
                |> Array.pairwise
                |> Array.forall (fun ((pts, duration), (nextPts, _)) -> pts + duration <= nextPts)

            let timingCoverage =
                timingEntries
                |> Array.map (fun entry ->
                    let sample = reader.ReadTiming(entry)
                    sample.PtsTicks, sample.DurationTicks)

            // Negative control: an overlapping pair must fail, otherwise the check
            // above would pass vacuously and guard nothing.
            let overlapDetected =
                not (coverageNoOverlap [| (0L, frameDuration * 2L); (frameDuration, frameDuration) |])

            let coverageOk = coverageNoOverlap timingCoverage && overlapDetected

            let coverageDetail =
                if coverageOk then
                    $"{timingCoverage.Length} timing samples, no declared coverage overlaps the next sample; negative control rejected"
                else
                    let dump =
                        timingCoverage
                        |> Array.map (fun (pts, dur) -> $"pts={pts} dur={dur}")
                        |> String.concat "; "

                    $"overlapping coverage (negativeControl={overlapDetected}): {dump}"


            let at time = Mdkg.SemanticGraph.reconstructAt reader time

            let g0 = at 0L
            let g1 = at frameDuration
            let g2 = at (frameDuration * 2L)

            let graphOk =
                match g0, g1, g2 with
                | Some s0, Some s1, Some s2 ->
                    s0.Nodes.Count = 2
                    && s0.Edges.Count = 1
                    && s1.Nodes.Count = 3
                    && s1.Edges.Count = 2
                    // n2 removed => n1, n3 remain and both edges are pruned.
                    && s2.Nodes.Count = 2
                    && s2.Edges.Count = 0
                    && s2.Nodes.ContainsKey "n1"
                    && s2.Nodes.ContainsKey "n3"
                    && not (s2.Nodes.ContainsKey "n2")
                | _ -> false

            let graphDetail =
                match g0, g1, g2 with
                | Some s0, Some s1, Some s2 ->
                    $"t0 ={s0.Nodes.Count}n/{s0.Edges.Count}e, t1 ={s1.Nodes.Count}n/{s1.Edges.Count}e, t2 ={s2.Nodes.Count}n/{s2.Edges.Count}e"
                | _ -> "reconstruction returned None; no keyframe found at or before the requested time"

            // 5. Carrier encode/decode symmetry, as used by the mp4 mett track.
            let carrier =
                { LayerId = Mdkg.LayerId.Timing
                  PtsTicks = 12345L
                  DurationTicks = frameDuration
                  Flags = uint32 Mdkg.MdkgSampleFlags.KeyFrame
                  Codec = Mdkg.Registry.Timing.Codec
                  Payload = [| 1uy; 2uy; 3uy; 4uy; 5uy |] }

            let decoded = carrier |> Mdkg.Carrier.encode |> Mdkg.Carrier.decode

            let carrierOk =
                decoded.LayerId = carrier.LayerId
                && decoded.PtsTicks = carrier.PtsTicks
                && decoded.DurationTicks = carrier.DurationTicks
                && decoded.Flags = carrier.Flags
                && decoded.Codec = carrier.Codec
                && decoded.Payload = carrier.Payload

            // 6. Unknown layers must be skippable: an unregistered id reads empty
            // rather than throwing, so future layers stay forward-compatible.
            let unknownOk =
                try
                    reader.ReadLayer(9999u).Length = 0
                with _ ->
                    false

            // 7. Schema path addressing: format/parse round-trip and resolution.
            let samplePath = MdkgIntel.makePath Mdkg.Registry.OcrText.Name frameDuration (Some "/ocr/text")
            let formatted = MdkgIntel.formatPath samplePath
            let reparsed = MdkgIntel.tryParsePath formatted

            let pathParseOk =
                reparsed = Some samplePath
                && formatted = $"mdkg://ocr-text@{frameDuration}#/ocr/text"
                && MdkgIntel.tryParsePath "not-a-path" = None
                && MdkgIntel.tryParsePath "mdkg://timing@notanumber" = None

            let resolvedValue = MdkgIntel.resolve reader samplePath
            let resolveOk = resolvedValue = Some "Open the Settings dialog"

            // Nested array pointer resolution.
            let nestedOk =
                (MdkgIntel.resolve reader (MdkgIntel.makePath Mdkg.Registry.UiAffordance.Name 0L (Some "/hints/0/label"))) = Some "Start"

            // Missing pointers and missing samples must return None, not throw.
            let missingOk =
                MdkgIntel.resolve reader (MdkgIntel.makePath Mdkg.Registry.OcrText.Name 0L (Some "/does/not/exist")) = None
                && MdkgIntel.resolve reader (MdkgIntel.makePath Mdkg.Registry.OcrText.Name 999999L (Some "/ocr/text")) = None

            // 8. Streaming timeline must be globally PTS-ordered across layers
            // and must not read payloads to enumerate.
            let timelineItems = MdkgIntel.fullTimeline reader |> Seq.toArray

            let ordered =
                timelineItems
                |> Array.pairwise
                |> Array.forall (fun (a, b) -> a.Entry.PtsTicks <= b.Entry.PtsTicks)

            let timelineOk = timelineItems.Length = 10 && ordered

            let windowItems =
                MdkgIntel.window reader 0L frameDuration |> Seq.toArray

            let windowOk =
                windowItems.Length > 0
                && windowItems |> Array.forall (fun item -> item.Entry.PtsTicks < frameDuration)

            // 9. Runbook emission is deterministic and every proof re-resolves.
            let runbook = MdkgIntel.buildRunbook reader
            let runbookAgain = MdkgIntel.buildRunbook reader

            let deterministic =
                runbook.StepCount = runbookAgain.StepCount
                && Array.forall2
                    (fun (a: MdkgIntel.RunbookStep) (b: MdkgIntel.RunbookStep) ->
                        a.PtsTicks = b.PtsTicks
                        && a.Title = b.Title
                        && a.Proofs.Length = b.Proofs.Length)
                    runbook.Steps
                    runbookAgain.Steps

            let runbookOk =
                runbook.StepCount = 2
                && deterministic
                && runbook.Steps[0].Title = "Start"
                && runbook.Steps[1].Title = "Settings"
                && runbook.Steps |> Array.forall (fun step -> step.Proofs.Length > 0)

            let verification = MdkgIntel.verifyRunbook reader runbook

            let verifyOk =
                verification.Verified
                && verification.TotalProofs = verification.ResolvedProofs
                && verification.MismatchedProofs = 0
                && verification.TotalProofs > 0

            let markdown = MdkgIntel.toMarkdown runbook

            let markdownOk =
                markdown.Contains("# Yumlog Runbook")
                && markdown.Contains("mdkg://ocr-text@")
                && markdown.Contains("Settings")

            let resolvedText = defaultArg resolvedValue "<none>"

            [| check "mdkg.layerTable.roundTrip" layerOk layerDetail
               check "mdkg.header.fixed128" headerOk $"headerLength={header.HeaderLength} timescale={header.MovieTimescale} fileLength={fileLength}"
               check "mdkg.timing.roundTrip" timingOk $"{timingEntries.Length} timing samples"
               check "mdkg.timing.coverageNoOverlap" coverageOk coverageDetail
               check "mdkg.semanticGraph.reconstruct" graphOk graphDetail
               check "mdkg.carrier.symmetry" carrierOk "MDS1 carrier encode/decode is symmetric"
               check "mdkg.unknownLayer.skip" unknownOk "unregistered layer id reads as empty"
               check "intel.path.parseFormat" pathParseOk $"canonical form '{formatted}' round-trips; malformed input rejected"
               check "intel.path.resolve" (resolveOk && nestedOk) $"pointer resolution: /ocr/text -> {resolvedText}, /hints/0/label -> Start"
               check "intel.path.missingIsNone" missingOk "absent pointers and absent samples resolve to None without throwing"
               check "intel.timeline.ordered" timelineOk $"{timelineItems.Length} samples merged across layers in PTS order"
               check "intel.timeline.window" windowOk $"{windowItems.Length} samples in [0,{frameDuration}) reasoning window"
               check "intel.runbook.deterministic" runbookOk $"{runbook.StepCount} steps, stable across repeated builds"
               check "intel.runbook.proofsVerify" verifyOk $"{verification.ResolvedProofs}/{verification.TotalProofs} proofs re-resolved, {verification.MismatchedProofs} drifted"
               check "intel.runbook.markdown" markdownOk "markdown renders with machine-resolvable citations" |]
        finally
            try
                if not (String.IsNullOrWhiteSpace(sampleOut)) && File.Exists(path) then
                    match Path.GetDirectoryName(Path.GetFullPath(sampleOut)) with
                    | null | "" -> ()
                    | parent -> Directory.CreateDirectory(parent) |> ignore

                    File.Copy(path, sampleOut, true)
            with _ ->
                ()

            try
                if File.Exists(path) then File.Delete(path)
            with _ ->
                ()

    let private encoderProbe () =
        // Capability probes are reported, never asserted: this machine may or may
        // not have a usable NVENC device or an x265 shared library.
        let nvenc =
            try
                let dll = Environment.GetEnvironmentVariable("SystemRoot")

                let systemRoot =
                    match dll with
                    | null -> @"C:\Windows"
                    | root -> root

                let path = Path.Combine(systemRoot, "System32", "nvEncodeAPI64.dll")
                File.Exists(path)
            with _ ->
                false

        [| check "probe.nvenc.driverDll" true (if nvenc then "nvEncodeAPI64.dll present" else "nvEncodeAPI64.dll not found; NVENC backend unavailable") |]

    let private childCleanup () =
        // Studio must never leave helper processes behind: a tracked child (and
        // its descendants) has to die when the shell calls killAll().
        let passed, detail =
            try
                let systemRoot =
                    match Environment.GetEnvironmentVariable("SystemRoot") with
                    | null -> @"C:\Windows"
                    | root -> root
                let info = Diagnostics.ProcessStartInfo(Path.Combine(systemRoot, "System32", "cmd.exe"), "/d /c ping -n 30 127.0.0.1 >nul",
                                                        UseShellExecute = false, CreateNoWindow = true)
                use child = new Diagnostics.Process(StartInfo = info)
                child.Start() |> ignore
                let tracked = ChildProcesses.track child
                ChildProcesses.killAll ()
                let exited = child.WaitForExit(5000)
                tracked.Dispose()
                let remaining = ChildProcesses.count ()
                exited && remaining = 0, $"tracked child exited={exited}, registry remaining={remaining}"
            with error ->
                false, error.Message
        [| check "process.children.killedOnExit" passed detail |]

    let private agentCard31 () =
        // Semantic decimation emits DarbotLM/ac3.1 AgentCard 3.1 documents. The card
        // format comes from the embedded schema, so these checks exercise that schema.
        let schemaCase, emitCase, rejectCase, versionCase =
            try
                let schema = AgentCard31.schema ()
                let profile = AgentCard31.profile ()
                let schemaOk = schema.Kind = "CopilotStudioAgentCard" && schema.Version = "3.1"
                let directory = Path.Combine(Path.GetTempPath(), "yumlog-agentcard31-selftest-" + Guid.NewGuid().ToString("N"))
                Directory.CreateDirectory(directory) |> ignore
                try
                    let evidence = Path.Combine(directory, "atomic-library.json")
                    File.WriteAllText(evidence, "{\"cards\":[]}")
                    let sha = String('a', 64)
                    let knowledge : AgentCard31.KnowledgeFile array =
                        [| { Name = "Atomic library"; Path = evidence; Sha256 = AgentCard31.sha256File evidence; Description = "self-test" } |]
                    let topics : AgentCard31.TopicSeed array =
                        [| { Modality = "audio"; CardCount = 2; Phrases = [| "decimation"; "decimation"; "speech" |] }
                           { Modality = "video"; CardCount = 0; Phrases = [||] } |]
                    let card = AgentCard31.build schema profile (Path.Combine(directory, "sample.mp4")) sha knowledge topics [| "cardCount", "2" |]
                    let cardPath = Path.Combine(directory, profile.FileName)
                    AgentCard31.write schema cardPath card
                    let reread = Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cardPath))
                    let rereadErrors =
                        match reread with
                        | null -> [| "card did not parse" |]
                        | node -> AgentCard31.validate node
                    let emitOk = rereadErrors.Length = 0 && string card["kind"] = schema.Kind && string card["schemaVersion"] = schema.Version
                    let broken = card.DeepClone()
                    let brokenErrors =
                        match broken with
                        | :? Text.Json.Nodes.JsonObject as bad ->
                            bad["kind"] <- Text.Json.Nodes.JsonValue.Create("Other")
                            bad["unexpected"] <- Text.Json.Nodes.JsonValue.Create(1)
                            match bad["metadata"] with
                            | :? Text.Json.Nodes.JsonObject as metadata -> metadata["count"] <- Text.Json.Nodes.JsonValue.Create(2)
                            | _ -> ()
                            bad.Remove("name") |> ignore
                            AgentCard31.validate bad
                        | _ -> [||]
                    let rejectOk = brokenErrors.Length = 4
                    let mismatch =
                        """{"$id":"https://x/agent-card/9.9/s.json","properties":{"kind":{"const":"K"},"schemaVersion":{"examples":["3.1"]}}}"""
                    let versionOk =
                        try AgentCard31.parseSchema mismatch |> ignore; false
                        with :? InvalidOperationException -> true
                    let rereadText = String.Join("; ", rereadErrors)
                    let brokenText = String.Join("; ", brokenErrors)
                    check "agentcard31.schema.embedded" schemaOk $"kind={schema.Kind} version={schema.Version} id={schema.Id}",
                    check "agentcard31.emit.validates" emitOk $"{profile.FileName}: {rereadErrors.Length} violations ({rereadText})",
                    check "agentcard31.validator.rejects" rejectOk $"{brokenErrors.Length} violations: {brokenText}",
                    check "agentcard31.schema.versionMismatchRejected" versionOk "a schema whose $id version differs from its schemaVersion example is refused"
                finally
                    try Directory.Delete(directory, true) with _ -> ()
            with error ->
                let failed name = check name false error.Message
                failed "agentcard31.schema.embedded", failed "agentcard31.emit.validates", failed "agentcard31.validator.rejects", failed "agentcard31.schema.versionMismatchRejected"
        [| schemaCase; emitCase; rejectCase; versionCase |]

    let private updateCheck () =
        // Pure parts of the launch-time update check, plus a quiet offline failure.
        let semverOk =
            UpdateCheck.compareVersions "v0.7.0" "0.6.0" = Some 1
            && UpdateCheck.compareVersions "0.6.0+abc123" "v0.6.0" = Some 0
            && UpdateCheck.compareVersions "0.6.0" "0.10.0" = Some(-1)
            && UpdateCheck.compareVersions "1.0.0-rc.1" "1.0.0" = Some(-1)
            && UpdateCheck.compareVersions "0.7" "0.7.0" = Some 0
            && UpdateCheck.compareVersions "latest" "0.6.0" = None
        let parsed = UpdateCheck.parseRelease """{"tag_name":"v0.7.0","html_url":"https://github.com/DarbotLM/yumlog/releases/tag/v0.7.0","draft":false}"""
        let parseOk =
            parsed = Some("v0.7.0", "https://github.com/DarbotLM/yumlog/releases/tag/v0.7.0")
            && UpdateCheck.parseRelease """{"message":"Not Found"}""" = None
            && UpdateCheck.parseRelease "not json" = None
        let settings = UpdateCheck.defaults
        let statusOf current = (UpdateCheck.evaluate settings current (Option.get parsed)).Status
        let evaluateOk =
            statusOf "0.6.0" = "update-available" && statusOf "0.7.0" = "up-to-date" && statusOf "0.8.0" = "ahead"
        let layered =
            UpdateCheck.applyJson settings """{"update":{"repo":"DarbotLM/yumlog","enabled":false,"timeoutMs":1500}}"""
            |> UpdateCheck.applyEnvironment (function
                | "YUMLOG_UPDATE_REPO" -> Some "DarbotLM/yumlog"
                | "YUMLOG_UPDATE_CHECK" -> Some "1"
                | _ -> None)
        let layeringOk =
            layered.Repo = "DarbotLM/yumlog" && layered.Enabled && layered.TimeoutMs = 1500
            && (UpdateCheck.applyJson settings "{ broken").Repo = settings.Repo
            && UpdateCheck.isValidRepo "DarbotLM/yumlog" && not (UpdateCheck.isValidRepo "https://evil/x")
        let disabled = (UpdateCheck.check { settings with Enabled = false } "0.6.0").GetAwaiter().GetResult()
        let watch = Diagnostics.Stopwatch.StartNew()
        // Port 9 (discard) on loopback refuses at once: the check must answer "unavailable", not throw.
        let offline = (UpdateCheck.check { settings with ApiBase = "http://127.0.0.1:9"; TimeoutMs = 1500 } "0.6.0").GetAwaiter().GetResult()
        watch.Stop()
        let offlineOk = offline.Status = "unavailable" && watch.ElapsedMilliseconds < 5000L
        let logOk =
            let line = UpdateCheck.logLine offline
            line.Contains("update-check repo=DarbotLM/yumlog") && line.Contains("result=unavailable")
        [| check "update.semver.compare" semverOk "v-prefix, +build, numeric minor, prerelease and two-part versions"
           check "update.release.parse" parseOk "tag_name/html_url read; error bodies and bad JSON rejected"
           check "update.evaluate" evaluateOk "older, equal and newer running versions"
           check "update.settings.layering" layeringOk $"config then environment: repo={layered.Repo} enabled={layered.Enabled}"
           check "update.disabled" (disabled.Status = "disabled") disabled.Detail
           check "update.offline.quiet" offlineOk $"{offline.Status} in {watch.ElapsedMilliseconds} ms ({offline.Detail})"
           check "update.logLine" logOk "log line names the repo and the result" |]

    let private specsCollect () =
        let passed, detail =
            try
                let specs = SystemSpecs.collect ()
                let tags = SystemSpecs.tags specs
                let ok =
                    specs.DeviceName <> "" && specs.Processor <> "" && specs.InstalledRamGb > 0.0
                    && specs.OsEdition <> "" && specs.OsBuild <> "" && specs.Volumes.Length > 0
                    && tags |> Array.contains "system-specs"
                ok, $"{specs.DeviceName}: {specs.Processor}, {specs.InstalledRamGb} GB, {specs.OsEdition} {specs.OsVersion} build {specs.OsBuild}, {specs.Gpus.Length} GPU(s), {specs.Volumes.Length} volume(s)"
            with error -> false, error.Message
        let config =
            SystemSpecs.applyJson SystemSpecs.defaults """{"specs":{"settingsUri":"ms-settings:display","waitMs":5,"captureMethod":"screen"}}"""
        let configOk = config.SettingsUri = "ms-settings:display" && config.WaitMs = 1000 && config.CaptureMethod = "screen"
        [| check "specs.collect" passed detail
           check "specs.settings.schema" configOk "specs section read with clamped waits" |]


    let private studioContracts () =
        let orderOk = StudioContract.bitcubeBetweenInsightsAndLibrary ()
        let bitcubeIndex = (StudioContract.tabKeys |> Array.tryFindIndex (fun key -> key = "bitcube") |> Option.defaultValue -1)
        let labelOk = bitcubeIndex >= 0 && StudioContract.tabLabels[bitcubeIndex] = "bitcube"
        let layersOk = StudioContract.bitcubeLayerNames = [| "signal"; "tonality"; "confidence"; "quality" |]
        let requiredOk =
            StudioContract.cubeIhdrRequiredFields = [| "source_sha256"; "sample_rate_hz"; "bin_frames"; "time_bins"; "freq_bins"; "duration_ms"; "covers_ms"; "inv_hdr_ppm"; "cube_revision"; "n_points" |]
        [| check "studio.bitcube-tab-order" (orderOk && labelOk) "bitcube sits between Insights and Library"
           check "studio.bitcube-layers" layersOk "signal, tonality, confidence and quality layers"
           check "studio.cube-ihdr-fields" requiredOk "cube_ihdr required identity fields" |]

    let private reviewImport () =
        let root = Path.Combine(Environment.CurrentDirectory, "dist", "ReviewImportSelfTest-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        try
            File.WriteAllText(
                Path.Combine(root, "yumlog-native-results.json"),
                """{"films":[{"id":"fixture","sha256":"source-sha","captions":null}]}"""
            )
            File.WriteAllText(
                Path.Combine(root, "winrt-ocr-results.json"),
                """{"frames":[{"film":"fixture","frame":"fixture.png","sha256":"frame-sha","timestampSeconds":0,"sourceFrameIndex":0,"isAvailable":true,"text":"fixture","lines":[]}]}"""
            )
            ReviewImport.run root false
            let output = Path.Combine(root, "fixture-evidence.mdkg")
            [| check
                   "review-import.deserializeAndWrite"
                   (File.Exists(output) && FileInfo(output).Length > 128L)
                   "review-import JSON DTOs deserialize and emit an MDKG evidence file" |]
        finally
            Directory.Delete(root, true)


    let private studioProfile () =
        let results = ResizeArray<SelfTestCase>()
        let verify name test =
            try
                let passed, detail = test ()
                results.Add(check ("profile." + name) passed detail)
            with error -> results.Add(check ("profile." + name) false error.Message)
        let root = Path.Combine(Environment.CurrentDirectory, "dist", "ProfileSelfTest-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        try
            let local = Path.Combine(root, "current-user")
            let commercial, consumer = Path.Combine(local, "OneDrive - Work"), Path.Combine(local, "OneDrive")
            let documents, pictures, videos = Path.Combine(local, "Documents"), Path.Combine(local, "Pictures"), Path.Combine(local, "Videos")
            let screenshots = Path.Combine(pictures, "Screenshots")
            verify "folders.onedrive" (fun () ->
                let value = StudioProfile.resolveFolders [| commercial; consumer |] documents pictures videos screenshots
                value.Documents = Path.Combine(commercial, "Documents", "Yumlog")
                && value.Pictures = Path.Combine(commercial, "Pictures", "Yumlog")
                && value.Videos = Path.Combine(commercial, "Videos", "Yumlog") && value.Screenshots = screenshots,
                "OneDrive output folders stay separate from the current user's local screenshot gallery")
            verify "folders.redirected" (fun () ->
                let redirectedDocs = Path.Combine(consumer, "Personal Documents")
                let redirectedPics = Path.Combine(commercial, "Images")
                let value = StudioProfile.resolveFolders [| commercial; consumer |] redirectedDocs redirectedPics videos screenshots
                value.Documents = Path.Combine(redirectedDocs, "Yumlog")
                && value.Pictures = Path.Combine(redirectedPics, "Yumlog")
                && value.Videos = Path.Combine(consumer, "Videos", "Yumlog") && value.OneDriveRoot = consumer,
                "KnownFolder redirections win over constructing paths under a different account")
            verify "folders.windows" (fun () ->
                let value = StudioProfile.resolveFolders [||] documents pictures videos screenshots
                value.Documents = Path.Combine(documents, "Yumlog") && value.Pictures = Path.Combine(pictures, "Yumlog")
                && value.Videos = Path.Combine(videos, "Yumlog") && value.Mode = "windows",
                "Without OneDrive, outputs use the Windows KnownFolders")
            verify "migration.defaultsOnly" (fun () ->
                let custom = Path.Combine(root, "custom")
                StudioProfile.migrateScreenshotDirectory screenshots @"C:\Users\darbot\Pictures\Screenshots\" = screenshots
                && StudioProfile.migrateScreenshotDirectory screenshots "" = screenshots
                && StudioProfile.migrateScreenshotDirectory screenshots custom = custom
                && StudioProfile.migrateOutputDirectory root documents (Path.Combine(root, "Exports")) = documents
                && StudioProfile.migrateOutputDirectory root documents custom = custom,
                "Only blank settings and exact obsolete app defaults migrate; custom paths survive")
            let folders = StudioProfile.workspaceFolders root
            verify "folders.isolated" (fun () ->
                folders.Mode = "isolated" && folders.OneDriveRoot = ""
                && [| folders.Documents; folders.Pictures; folders.Videos |] |> Array.forall (fun path -> path.StartsWith(root, StringComparison.OrdinalIgnoreCase)),
                "Alternate workspace roots cannot write output to production OneDrive")
            let manager = StudioProfile.Manager(root, folders)
            verify "snapshot.cached" (fun () ->
                let before = ChildProcesses.count ()
                let one, two = manager.Snapshot(screenshots), manager.Snapshot(screenshots)
                one = two && one.UserProfile = StudioProfile.userProfile ()
                && one.Connections.Length = 3 && one.Folders.Length = 4
                && one.Connections |> Array.forall (fun item -> item.Status <> "connected" && not item.Enabled)
                && ChildProcesses.count () = before && not (File.Exists(Path.Combine(root, "profile.json")))
                && not (Directory.Exists folders.Documents),
                "Snapshot is cached, does not create output folders, probe processes or claim authentication")
            verify "wsl.validation" (fun () ->
                let installed = StudioProfile.parseDistributions "\uFEFFU\u0000b\u0000u\u0000n\u0000t\u0000u\u0000\r\nUbuntu\r\nDebian\n"
                let rejected =
                    try StudioProfile.selectDistribution installed "Ubuntu; touch /tmp/no" "" |> ignore; false
                    with :? ArgumentException -> true
                installed = [| "Ubuntu"; "Debian" |]
                && StudioProfile.selectDistribution installed "" "Debian" = "Debian" && rejected,
                "WSL names are parsed from quiet output and selection must exactly match an installed distribution")
            verify "folder.allowlist" (fun () ->
                let rejected =
                    try manager.Folder("..\\secrets", screenshots) |> ignore; false
                    with :? ArgumentException -> true
                manager.Folder("pictures", screenshots) = folders.Pictures && rejected, "Folder commands reject arbitrary paths")
            verify "preferences.local" (fun () ->
                let prefs: StudioProfile.Preferences = { EnabledConnections = [| "copilot" |]; SelectedWslDistribution = "Debian" }
                NativeJson.write (Path.Combine(root, "profile.json")) prefs
                let restored = StudioProfile.Manager(root, folders)
                let initial = restored.Snapshot(screenshots)
                restored.Disconnect("copilot") |> ignore
                let reread = StudioProfile.Manager(root, folders).Snapshot(screenshots)
                initial.SelectedWslDistribution = "Debian"
                && (initial.Connections |> Array.find (fun item -> item.Id = "copilot")).Enabled
                && not ((reread.Connections |> Array.find (fun item -> item.Id = "copilot")).Enabled)
                && reread.SelectedWslDistribution = "Debian",
                "Adapter preferences persist under local workspace state; disconnect only changes Yumlog preferences")
            verify "probe.shimQuoting" (fun () ->
                let folder = Directory.CreateDirectory(Path.Combine(root, "quoted ' & %PATH% ! (shim)")).FullName
                let shim = Path.Combine(folder, "copilot.cmd")
                File.WriteAllText(shim, "@echo off\r\necho fixture-version-1.0\r\n")
                let info = StudioProfile.probeStartInfo shim [| "--version" |]
                let result = StudioProfile.runProbe 5000 info
                result = "fixture-version-1.0" && not (info.Arguments.Contains(folder)),
                "CMD shim paths with spaces/metacharacters are passed as data, not interpolated shell text")
            verify "probe.failure" (fun () ->
                let shim = Path.Combine(root, "failing.cmd")
                File.WriteAllText(shim, "@echo off\r\necho fixture-probe-failed 1>&2\r\nexit /b 17\r\n")
                let failure =
                    try StudioProfile.runProbe 5000 (StudioProfile.probeStartInfo shim [| "--version" |]) |> ignore; ""
                    with :? InvalidOperationException as error -> error.Message
                failure.Contains("17") && failure.Contains("fixture-probe-failed") && ChildProcesses.count () = 0,
                "Nonzero exit and stderr propagate; no success fallback and no tracked child remains")
            verify "probe.timeout" (fun () ->
                let shim = Path.Combine(root, "timeout.cmd")
                File.WriteAllText(shim, "@echo off\r\n\"%SystemRoot%\\System32\\ping.exe\" -n 30 127.0.0.1 >nul\r\n")
                let watch = Diagnostics.Stopwatch.StartNew()
                let timedOut =
                    try StudioProfile.runProbe 300 (StudioProfile.probeStartInfo shim [| "--version" |]) |> ignore; false
                    with :? TimeoutException -> true
                timedOut && watch.ElapsedMilliseconds < 5000L && ChildProcesses.count () = 0,
                $"Probe deadline and child-tree cleanup completed in {watch.ElapsedMilliseconds} ms")
            verify "probe.orphanCleanup" (fun () ->
                let shim = Path.Combine(root, "spawn-child.cmd")
                File.WriteAllText(shim, "@echo off\r\nstart \"\" /b \"%SystemRoot%\\System32\\ping.exe\" -n 30 127.0.0.1 >nul\r\necho fixture-descendant-started\r\nexit /b 0\r\n")
                let info = StudioProfile.probeStartInfo shim [| "--version" |]
                let watch = Diagnostics.Stopwatch.StartNew()
                let bounded =
                    try StudioProfile.runProbe 300 info = "fixture-descendant-started"
                    with :? TimeoutException -> true
                bounded && watch.ElapsedMilliseconds < 4000L && ChildProcesses.count () = 0,
                "The probe job waits for zero active descendants even after the command-shim parent exits")
        finally
            Directory.Delete(root, true)
        results.ToArray()

    let run (sampleOut: string) =
        let cases = Array.concat [ mdkgRoundTrip sampleOut; agentCard31 (); encoderProbe (); childCleanup (); updateCheck (); specsCollect (); studioContracts (); reviewImport (); studioProfile () ]
        let failed = cases |> Array.filter (fun case -> not case.Passed)

        { Passed = failed.Length = 0
          PassedCount = cases.Length - failed.Length
          FailedCount = failed.Length
          Cases = cases }
