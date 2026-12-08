namespace Paperboy.Desktop

open System
open System.Threading
open System.Threading.Tasks
open Paperboy.Desktop.Mcp

module PaperboyMode =
    let private hasFlag flag (args: string array) =
        args
        |> Array.exists (fun arg -> arg.Equals(flag, StringComparison.OrdinalIgnoreCase))

    let private log enabled message =
        if enabled || Environment.GetEnvironmentVariable("PAPERBOY_DEBUG") = "1" then
            Console.Error.WriteLine($"[{DateTime.UtcNow:O}] [Paperboy.Mcp] {message}")

    let runMcpAsync (args: string array) (token: CancellationToken) : Task<int> =
        task {
            let verbose = hasFlag "--verbose" args

            try
                if hasFlag "--http" args then
                    do! PaperboyMcpHttpHost.RunAsync(args, token)
                else
                    log verbose "Starting Paperboy MCP server."
                    do! PaperboyMcpServer.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), args, token)
                    log verbose "Paperboy MCP server stopped."

                return 0
            with
            | :? OperationCanceledException ->
                log verbose "Paperboy MCP server canceled."
                return 0
            | ex ->
                Console.Error.WriteLine($"[Paperboy.Mcp] Fatal error: {ex}")
                return 1
        }

    let runMcp args =
        task {
            use cancellation = new CancellationTokenSource()
            Console.CancelKeyPress.Add(fun eventArgs ->
                eventArgs.Cancel <- true
                cancellation.Cancel())
            return! runMcpAsync args cancellation.Token
        }
