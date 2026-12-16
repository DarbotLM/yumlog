namespace Yumlog.WidgetStudio.Packaging

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Yumlog.WidgetStudio.Domain
open Yumlog.WidgetStudio.Rendering
open Yumlog.WidgetStudio.Validation

[<CLIMutable>]
type WidgetPackageResult =
    { PackagePath: string
      WidgetId: string
      PackageId: string
      ByteLength: int64
      Entries: string array }

[<AbstractClass; Sealed>]
type WidgetPackageExporter =
    static let utf8NoBom = UTF8Encoding(false)

    static member ExportAsync(
        project: WidgetStudioProject,
        sourceManifestPath: string,
        schemaPath: string,
        packagePath: string,
        ?cancellationToken: CancellationToken) =
        WidgetPackageExporter.ExportAsync(
            project,
            sourceManifestPath,
            [| schemaPath |],
            packagePath,
            defaultArg cancellationToken CancellationToken.None)

    static member ExportAsync(
        project: WidgetStudioProject,
        sourceManifestPath: string,
        schemaPaths: string array,
        packagePath: string,
        ?cancellationToken: CancellationToken) =
        task {
            let project = WidgetStudioModelNormalization.normalizeProject project
            let report = WidgetStudioValidator.Validate(project)
            if not report.IsValid then
                invalidOp "Cannot package an invalid Widget Studio project."

            match Path.GetDirectoryName(packagePath) with
            | null -> ()
            | packageDirectory when not (String.IsNullOrWhiteSpace(packageDirectory)) ->
                Directory.CreateDirectory(packageDirectory) |> ignore
            | _ -> ()

            if File.Exists(packagePath) then
                File.Delete(packagePath)

            let token = defaultArg cancellationToken CancellationToken.None
            let entries = ResizeArray<string>()

            use archive = ZipFile.Open(packagePath, ZipArchiveMode.Create)
            token.ThrowIfCancellationRequested()
            WidgetPackageExporter.AddFile(archive, sourceManifestPath, "widget.json", entries)

            if project.Package.IncludeSchemas then
                let declaresCapabilities = project.Widget.Capabilities.Length > 0

                let applicableSchemas =
                    schemaPaths
                    |> Array.filter File.Exists
                    |> Array.filter (fun path ->
                        declaresCapabilities
                        || not (String.Equals(Path.GetFileName(path), WidgetCapabilityContract.ContractSchemaFileName, StringComparison.OrdinalIgnoreCase)))
                    |> Array.sortWith (fun left right ->
                        StringComparer.Ordinal.Compare(Path.GetFileName(left), Path.GetFileName(right)))

                for schemaPath in applicableSchemas do
                    WidgetPackageExporter.AddFile(archive, schemaPath, $"schemas/{Path.GetFileName(schemaPath)}", entries)

            if project.Package.IncludePreview then
                WidgetPackageExporter.AddText(archive, "preview/index.html", WidgetPreviewRenderer.Render(project, report), entries)

            if project.Package.IncludeCapabilityIndex && project.Widget.Capabilities.Length > 0 then
                let index = WidgetCapabilityIndex.Create(project)
                WidgetPackageExporter.AddText(archive, "capabilities/index.json", JsonSerializer.Serialize(index, WidgetStudioJson.Options), entries)

            WidgetPackageExporter.AddText(archive, "validation-report.json", JsonSerializer.Serialize(report, WidgetStudioJson.Options), entries)

            let capabilityContractSchemaId: string | null =
                if project.Widget.Capabilities.Length > 0 then
                    WidgetCapabilityContract.ContractSchemaId
                else
                    null

            let manifest =
                {| ProjectId = project.ProjectId
                   Name = project.Name
                   Version = project.Version
                   SchemaVersion = project.SchemaVersion
                   WidgetId = project.Widget.Id
                   PackageId = project.Package.PackageId
                   Format = project.Package.Format
                   CapabilityCount = project.Widget.Capabilities.Length
                   CapabilityContractSchemaId = capabilityContractSchemaId
                   CreatedUtc = DateTimeOffset.UtcNow
                   Entries = entries.ToArray() |}

            WidgetPackageExporter.AddText(archive, "package-manifest.json", JsonSerializer.Serialize(manifest, WidgetStudioJson.Options), entries)

            archive.Dispose()
            let packageInfo = FileInfo(packagePath)
            return
                { PackagePath = packageInfo.FullName
                  WidgetId = project.Widget.Id
                  PackageId = project.Package.PackageId
                  ByteLength = packageInfo.Length
                  Entries = entries.ToArray() }
        }

    static member private AddFile(archive: ZipArchive, filePath: string, entryName: string, entries: ResizeArray<string>) =
        let entry = archive.CreateEntry(entryName, CompressionLevel.Optimal)
        entry.LastWriteTime <- DateTimeOffset.UtcNow
        use entryStream = entry.Open()
        use fileStream = File.OpenRead(filePath)
        fileStream.CopyTo(entryStream)
        entries.Add(entryName)

    static member private AddText(archive: ZipArchive, entryName: string, content: string, entries: ResizeArray<string>) =
        let entry = archive.CreateEntry(entryName, CompressionLevel.Optimal)
        entry.LastWriteTime <- DateTimeOffset.UtcNow
        use entryStream = entry.Open()
        use writer = new StreamWriter(entryStream, utf8NoBom)
        writer.Write(content)
        entries.Add(entryName)
