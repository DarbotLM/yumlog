namespace Wingen.Image.Cli

open System
open System.Collections.Generic
open System.Globalization

module internal WingenImageCommandLine =
    let private valueOptions =
        HashSet<string>(
            [| "--input"
               "--out"
               "--omniparser"
               "--local-endpoint"
               "--local-model"
               "--grid-cell-size"
               "--feature"
               "--reference"
               "--analysis"
               "--hevc"
               "--hevc-analysis" |])

    let private flags =
        HashSet<string>([| "--no-omni"; "--no-review"; "--provision-windows-models" |])

    let private common =
        HashSet<string>(
            [| "--omniparser"
               "--local-endpoint"
               "--local-model"
               "--no-omni"
               "--no-review" |])

    let Parse(args: string array) =
        if args.Length = 0 then
            raise (
                ArgumentException(
                    "Usage: wingen.image status | provision --feature ocr|description|all | analyze --input PATH --out DIR [--no-omni] [--no-review] [--grid-cell-size N] | eval --input IMAGE --reference JSON --analysis JSON --out DIR [--hevc PNG --hevc-analysis JSON] | version | selftest"))
        let command = args[0]
        if not (Array.contains command [| "status"; "provision"; "analyze"; "eval"; "version"; "selftest" |]) then
            raise (ArgumentException($"Unknown command '{command}'."))
        let options = Dictionary<string, string>(StringComparer.Ordinal)
        let mutable index = 1
        while index < args.Length do
            let key = args[index]
            let allowed =
                match command with
                | "status" -> common.Contains(key)
                | "analyze" ->
                    common.Contains(key)
                    || Array.contains key [| "--input"; "--out"; "--grid-cell-size"; "--provision-windows-models" |]
                | "provision" -> key = "--feature"
                | "eval" ->
                    Array.contains
                        key
                        [| "--input"; "--out"; "--reference"; "--analysis"; "--hevc"; "--hevc-analysis" |]
                | _ -> false
            if not allowed || (not (valueOptions.Contains(key)) && not (flags.Contains(key))) then
                raise (ArgumentException($"Unknown argument '{key}' for {command}."))
            if options.ContainsKey(key) then
                raise (ArgumentException($"Duplicate argument '{key}'."))
            if flags.Contains(key) then
                options[key] <- "true"
            else
                index <- index + 1
                if index >= args.Length
                   || args[index].StartsWith("--", StringComparison.Ordinal)
                   || String.IsNullOrWhiteSpace(args[index]) then
                    raise (ArgumentException($"Missing value for '{key}'."))
                options[key] <- args[index]
            index <- index + 1
        if command = "analyze"
           && (not (options.ContainsKey("--input")) || not (options.ContainsKey("--out"))) then
            raise (
                ArgumentException(
                    "analyze requires --input PATH and --out DIR. Existing artifacts are never overwritten."))
        if command = "provision" then
            let mutable feature = ""
            if not (options.TryGetValue("--feature", &feature))
               || not (Array.contains feature [| "ocr"; "description"; "all" |]) then
                raise (ArgumentException("provision requires --feature ocr|description|all."))
        if command = "eval"
           && [| "--input"; "--out"; "--reference"; "--analysis" |]
              |> Array.exists (options.ContainsKey >> not) then
            raise (
                ArgumentException(
                    "eval requires --input IMAGE --reference JSON --analysis JSON --out DIRECTORY; --hevc DECODED_IMAGE is optional."))
        if command = "eval"
           && options.ContainsKey("--hevc-analysis")
           && not (options.ContainsKey("--hevc")) then
            raise (ArgumentException("--hevc-analysis requires --hevc DECODED_IMAGE."))
        command, options

    let GridCellSize(value: string) =
        match Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, size -> size
        | _ -> raise (ArgumentException("--grid-cell-size must be an integer."))
