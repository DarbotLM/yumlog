using System.Reflection;
using System.Text;
using System.Text.Json;
using Wingen.Image;

namespace Wingen.Image.Cli;

internal static class Program
{
    private static readonly HashSet<string> ValueOptions = ["--input", "--out", "--omniparser", "--local-endpoint", "--local-model", "--grid-cell-size", "--feature", "--reference", "--analysis", "--hevc", "--hevc-analysis"];
    private static readonly HashSet<string> Flags = ["--no-omni", "--no-review", "--provision-windows-models"];
    private static readonly HashSet<string> Common = ["--omniparser", "--local-endpoint", "--local-model", "--no-omni", "--no-review"];

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        try
        {
            var (command, options) = Parse(args);
            string output;
            if (command == "version")
                output = Json.Write(new { name = "wingen.image", version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3), schema = "urn:wingen.image:version:v1" });
            else if (command == "selftest") output = await SelfTest.RunAsync(cancellation.Token);
            else if (command == "eval") output = ImageEvaluation.Run(options);
            else if (command == "provision") output = await WingenImageRuntime.ProvisionJsonAsync(options["--feature"], cancellation.Token);
            else
            {
                var request = new ImageRequest
                {
                    InputPath = options.GetValueOrDefault("--input", ""),
                    OutputDirectory = options.GetValueOrDefault("--out"),
                    OmniParserEndpoint = options.GetValueOrDefault("--omniparser", "http://127.0.0.1:5118/omniparser"),
                    LocalModelEndpoint = options.GetValueOrDefault("--local-endpoint", "http://127.0.0.1:5118/ollama"),
                    LocalModel = options.GetValueOrDefault("--local-model", "qwen3-vl:2b-instruct"),
                    EnableOmniParser = !options.ContainsKey("--no-omni"),
                    EnableLocalReview = !options.ContainsKey("--no-review"),
                    ProvisionWindowsModels = options.ContainsKey("--provision-windows-models")
                };
                if (options.TryGetValue("--grid-cell-size", out var cell))
                {
                    if (!int.TryParse(cell, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int size))
                        throw new ArgumentException("--grid-cell-size must be an integer.");
                    request.GridCellSize = size;
                }
                output = command == "status"
                    ? await WingenImageRuntime.StatusJsonAsync(request, cancellation.Token)
                    : await WingenImageRuntime.AnalyzeJsonAsync(request, cancellation.Token);
            }
            Console.Out.WriteLine(output);
            using var document = JsonDocument.Parse(output);
            if (document.RootElement.TryGetProperty("status", out var status))
            {
                if (status.GetString() == "failed") return 1;
                if (status.GetString() == "partial") return 2;
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            Console.Out.WriteLine(Json.Write(new { schema = "urn:wingen.image:error:v1", status = "failed", error = new { type = error.GetType().Name, message = error.Message } }));
            return error is ArgumentException ? 64 : 1;
        }
    }

    internal static (string Command, Dictionary<string, string> Options) Parse(string[] args)
    {
        if (args.Length == 0) throw new ArgumentException("Usage: wingen.image status | provision --feature ocr|description|all | analyze --input PATH --out DIR [--no-omni] [--no-review] [--grid-cell-size N] | eval --input IMAGE --reference JSON --analysis JSON --out DIR [--hevc PNG --hevc-analysis JSON] | version | selftest");
        string command = args[0];
        if (command is not ("status" or "provision" or "analyze" or "eval" or "version" or "selftest"))
            throw new ArgumentException($"Unknown command '{command}'.");
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i++)
        {
            string key = args[i];
            bool allowed = command switch
            {
                "status" => Common.Contains(key),
                "analyze" => Common.Contains(key) || key is "--input" or "--out" or "--grid-cell-size" or "--provision-windows-models",
                "provision" => key == "--feature",
                "eval" => key is "--input" or "--out" or "--reference" or "--analysis" or "--hevc" or "--hevc-analysis",
                _ => false
            };
            if (!allowed || !(ValueOptions.Contains(key) || Flags.Contains(key))) throw new ArgumentException($"Unknown argument '{key}' for {command}.");
            if (options.ContainsKey(key)) throw new ArgumentException($"Duplicate argument '{key}'.");
            if (Flags.Contains(key)) options[key] = "true";
            else
            {
                if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i]))
                    throw new ArgumentException($"Missing value for '{key}'.");
                options[key] = args[i];
            }
        }
        if (command == "analyze" && (!options.ContainsKey("--input") || !options.ContainsKey("--out")))
            throw new ArgumentException("analyze requires --input PATH and --out DIR. Existing artifacts are never overwritten.");
        if (command == "provision" && (!options.TryGetValue("--feature", out var feature) || feature is not ("ocr" or "description" or "all")))
            throw new ArgumentException("provision requires --feature ocr|description|all.");
        if (command == "eval" && new[] { "--input", "--out", "--reference", "--analysis" }.Any(key => !options.ContainsKey(key)))
            throw new ArgumentException("eval requires --input IMAGE --reference JSON --analysis JSON --out DIRECTORY; --hevc DECODED_IMAGE is optional.");
        if (command == "eval" && options.ContainsKey("--hevc-analysis") && !options.ContainsKey("--hevc"))
            throw new ArgumentException("--hevc-analysis requires --hevc DECODED_IMAGE.");
        return (command, options);
    }
}
