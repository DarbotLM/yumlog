namespace Yumlog.Native

open System
open System.IO
open System.Text

type private NativeAssetMarker = class end

module NativeAssets =
    let openStream (name: string) =
        match typeof<NativeAssetMarker>.Assembly.GetManifestResourceStream("Yumlog.Native.Assets." + name) with
        | null -> raise (FileNotFoundException($"Embedded Native asset is missing: {name}"))
        | stream -> stream

    let readBytes name =
        use stream = openStream name
        use buffer = new MemoryStream()
        stream.CopyTo buffer
        buffer.ToArray()

    let readText name =
        use stream = openStream name
        use reader = new StreamReader(stream, UTF8Encoding(false, true))
        reader.ReadToEnd()

    let studioContentType path =
        match path with
        | "/index.html" -> Some "text/html; charset=utf-8"
        | "/studio.js" -> Some "text/javascript; charset=utf-8"
        | "/studio.css" -> Some "text/css; charset=utf-8"
        | "/branding/yls-header-icon.svg" -> Some "image/svg+xml"
        | "/paperboy-source-card.schema.json"
        | "/paperboy-video-card.schema.json"
        | "/schemas/asset-object.schema.json" -> Some "application/json; charset=utf-8"
        | _ -> None
