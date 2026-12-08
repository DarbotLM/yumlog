namespace Yumlog.WidgetStudio.Rendering

open System
open System.Linq
open System.Net
open System.Text
open System.Text.Json
open Yumlog.WidgetStudio.Domain
open Yumlog.WidgetStudio.Validation

[<AbstractClass; Sealed>]
type WidgetPreviewRenderer =
    static member Render(project: WidgetStudioProject) =
        let project = WidgetStudioModelNormalization.normalizeProject project
        let report = WidgetStudioValidator.Validate(project)
        WidgetPreviewRenderer.Render(project, report)

    static member Render(project: WidgetStudioProject, report: WidgetValidationReport) =
        let project = WidgetStudioModelNormalization.normalizeProject project
        let widget = project.Widget
        let validation = report

        let builder = StringBuilder()
        builder.AppendLine("<!doctype html>") |> ignore
        builder.AppendLine("<html lang=\"en\">") |> ignore
        builder.AppendLine("<head>") |> ignore
        builder.AppendLine("  <meta charset=\"utf-8\" />") |> ignore
        builder.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />") |> ignore
        builder.AppendLine($"  <title>{WidgetPreviewRenderer.Encode(widget.DisplayName)} Preview</title>") |> ignore
        builder.AppendLine("  <style>") |> ignore
        builder.AppendLine("    :root { color-scheme: dark; --bg: #0f172a; --panel: #111827; --tile: #1f2937; --accent: #7c3aed; --text: #e5e7eb; --muted: #9ca3af; --ok: #22c55e; --warn: #f59e0b; --error: #ef4444; }") |> ignore
        builder.AppendLine("    body { margin: 0; font-family: Segoe UI, Arial, sans-serif; background: linear-gradient(135deg, #0f172a, #111827); color: var(--text); }") |> ignore
        builder.AppendLine("    main { max-width: 1120px; margin: 0 auto; padding: 32px; }") |> ignore
        builder.AppendLine("    .tile { border: 1px solid rgba(255,255,255,.12); border-radius: 24px; background: rgba(31,41,55,.88); box-shadow: 0 24px 72px rgba(0,0,0,.35); overflow: hidden; }") |> ignore
        builder.AppendLine("    .hero { padding: 28px; background: radial-gradient(circle at top right, rgba(124,58,237,.48), transparent 34%), var(--tile); }") |> ignore
        builder.AppendLine("    .badge { display: inline-flex; gap: 8px; align-items: center; padding: 6px 10px; border-radius: 999px; background: rgba(124,58,237,.22); color: #ddd6fe; font-size: 12px; text-transform: uppercase; letter-spacing: .08em; }") |> ignore
        builder.AppendLine("    .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(240px, 1fr)); gap: 16px; padding: 24px; }") |> ignore
        builder.AppendLine("    section, .card { border: 1px solid rgba(255,255,255,.10); border-radius: 18px; background: rgba(17,24,39,.84); padding: 18px; }") |> ignore
        builder.AppendLine("    h1, h2, h3 { margin: 0 0 10px; } p { color: var(--muted); line-height: 1.5; } code, pre { background: rgba(15,23,42,.9); border-radius: 12px; } pre { overflow: auto; padding: 14px; color: #c4b5fd; }") |> ignore
        builder.AppendLine("    ul { margin: 0; padding-left: 20px; } li { margin: 6px 0; } .ok { color: var(--ok); } .warning { color: var(--warn); } .error { color: var(--error); }") |> ignore
        builder.AppendLine("  </style>") |> ignore
        builder.AppendLine("</head>") |> ignore
        builder.AppendLine("<body>") |> ignore
        builder.AppendLine("  <main>") |> ignore
        builder.AppendLine("    <article class=\"tile\">") |> ignore
        builder.AppendLine("      <div class=\"hero\">") |> ignore
        builder.AppendLine($"        <span class=\"badge\">{WidgetPreviewRenderer.Encode(widget.Kind)} · {WidgetPreviewRenderer.Encode(widget.RefreshCadence.Mode)}</span>") |> ignore
        builder.AppendLine($"        <h1>{WidgetPreviewRenderer.Encode(widget.DisplayName)}</h1>") |> ignore
        builder.AppendLine($"        <p>{WidgetPreviewRenderer.Encode(widget.Description)}</p>") |> ignore
        builder.AppendLine($"        <p><strong>Widget id:</strong> <code>{WidgetPreviewRenderer.Encode(widget.Id)}</code></p>") |> ignore
        builder.AppendLine("      </div>") |> ignore
        builder.AppendLine("      <div class=\"grid\">") |> ignore
        builder.AppendLine(WidgetPreviewRenderer.RenderList("Data sources", widget.DataSources |> Seq.map (fun source -> $"{source.Id} ({source.Type}) -> {source.BindingRef}"))) |> ignore
        builder.AppendLine(WidgetPreviewRenderer.RenderList("ACP actions", widget.AcpActions |> Seq.map (fun action -> $"{action.Id} · {action.Capability} · {action.Permission}"))) |> ignore
        builder.AppendLine(WidgetPreviewRenderer.RenderList("APIM bindings", widget.ApimBindings |> Seq.map (fun binding -> $"{binding.Method} {binding.Route} · {binding.OperationId}"))) |> ignore
        builder.AppendLine(WidgetPreviewRenderer.RenderList("Render states", widget.Render.States |> Seq.map (fun state -> $"{state.Id} · {state.Title} · {state.Intent}"))) |> ignore
        builder.AppendLine("      </div>") |> ignore

        let capabilitiesMarkup = WidgetPreviewRenderer.RenderCapabilities(widget.Capabilities)
        if capabilitiesMarkup.Length > 0 then
            builder.AppendLine(capabilitiesMarkup) |> ignore

        builder.AppendLine("      <div class=\"grid\">") |> ignore
        builder.AppendLine("        <section>") |> ignore
        builder.AppendLine("          <h2>Refresh cadence</h2>") |> ignore
        builder.AppendLine($"          <p>Mode <code>{WidgetPreviewRenderer.Encode(widget.RefreshCadence.Mode)}</code>, interval <code>{widget.RefreshCadence.IntervalSeconds}s</code>, stale after <code>{widget.RefreshCadence.StaleAfterSeconds}s</code>.</p>") |> ignore
        builder.AppendLine("        </section>") |> ignore
        builder.AppendLine("        <section>") |> ignore
        builder.AppendLine("          <h2>Validation</h2>") |> ignore
        let cssClass = if validation.IsValid then "ok" else "error"
        let cssText = if validation.IsValid then "Ready for package handoff." else "Blocked until errors are fixed."
        builder.AppendLine($"          <p class=\"{cssClass}\">{cssText}</p>") |> ignore
        builder.AppendLine(WidgetPreviewRenderer.RenderIssues(validation.Issues)) |> ignore
        builder.AppendLine("        </section>") |> ignore
        builder.AppendLine("      </div>") |> ignore
        builder.AppendLine("      <div class=\"grid\">") |> ignore
        builder.AppendLine("        <section>") |> ignore
        builder.AppendLine("          <h2>Sample payload</h2>") |> ignore
        builder.AppendLine($"          <pre>{WidgetPreviewRenderer.Encode(WidgetPreviewRenderer.FirstSamplePayload(widget.DataSources))}</pre>") |> ignore
        builder.AppendLine("        </section>") |> ignore
        builder.AppendLine("        <section>") |> ignore
        builder.AppendLine("          <h2>Render bindings</h2>") |> ignore
        builder.AppendLine(WidgetPreviewRenderer.RenderList("Bindings", widget.Render.Bindings |> Seq.map (fun binding -> $"{binding.Id}: {binding.SourceId}{binding.FieldPath} -> {binding.Target} ({binding.Format})"))) |> ignore
        builder.AppendLine("        </section>") |> ignore
        builder.AppendLine("      </div>") |> ignore
        builder.AppendLine("    </article>") |> ignore
        builder.AppendLine("  </main>") |> ignore
        builder.AppendLine("</body>") |> ignore
        builder.AppendLine("</html>") |> ignore
        builder.ToString()

    static member private RenderList(title: string, rows: seq<string>) : string =
        let items =
            rows
            |> Seq.map (fun row -> $"<li>{WidgetPreviewRenderer.Encode(row)}</li>")
            |> String.concat ""

        $"""
<section>
  <h2>{WidgetPreviewRenderer.Encode(title)}</h2>
  <ul>{items}</ul>
</section>
"""

    static member private RenderCapabilities(capabilities: WidgetCapability array) : string =
        if capabilities.Length = 0 then
            ""
        else
            let groups =
                capabilities
                |> Seq.groupBy (fun capability -> capability.Kind)
                |> Seq.sortWith (fun (left, _) (right, _) ->
                    StringComparer.OrdinalIgnoreCase.Compare(left, right))
                |> Seq.map (fun (kind, group) ->
                    WidgetPreviewRenderer.RenderList(
                        $"Capabilities · {kind}",
                        group
                        |> Seq.map (fun capability ->
                            let permissions =
                                if capability.Permissions.Length = 0 then
                                    "no-permissions"
                                else
                                    String.Join("/", capability.Permissions)

                            $"{capability.Id} v{capability.ContractVersion} · {capability.Transport} · {capability.Stability} · {permissions} · {capability.Activation.Mode}")))
                |> String.concat Environment.NewLine

            $"""
<div class="grid">
{groups}
</div>
"""

    static member private RenderIssues(issues: WidgetValidationIssue array) : string =
        let rows =
            issues
            |> Seq.map (fun issue -> $"<li class=\"{WidgetPreviewRenderer.Encode(issue.Severity)}\">[{WidgetPreviewRenderer.Encode(issue.Severity)}] {WidgetPreviewRenderer.Encode(issue.Path)} {WidgetPreviewRenderer.Encode(issue.Message)}</li>")
            |> String.concat ""

        if String.IsNullOrEmpty(rows) then "<p>No validation issues.</p>" else $"<ul>{rows}</ul>"

    static member private FirstSamplePayload(sources: WidgetDataSource array) : string =
        match sources |> Array.tryFind (fun source -> source.SamplePayload.HasValue) with
        | Some source -> JsonSerializer.Serialize(source.SamplePayload.Value, JsonSerializerOptions(WriteIndented = true))
        | None -> "{}"

    static member private Encode(value: string) : string =
        WebUtility.HtmlEncode(if obj.ReferenceEquals(value, null) then "" else value)
