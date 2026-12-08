namespace Paperboy.Desktop

open System
open System.ComponentModel
open System.Windows
open System.Windows.Controls
open Paperboy.Desktop.Services

[<Sealed>]
type WidgetWindow private (window: Window, addYumshot: unit -> unit) =
    let modelManager = PaperboyModelManagerService()
    let orchestrators = LocalOrchestratorService()
    let expandedPanel = PaperboyXaml.find<Grid> window "ExpandedPanel"
    let statusText = PaperboyXaml.find<TextBlock> window "WidgetStatusText"
    let responseText = PaperboyXaml.find<TextBox> window "WidgetResponseText"
    let promptText = PaperboyXaml.find<TextBox> window "WidgetPromptText"
    let modelCombo = PaperboyXaml.find<ComboBox> window "WidgetModelCombo"

    let selectedModel () =
        PaperboyXaml.tryGetSelectedText modelCombo
        |> Option.defaultValue "qwen3-0.6b"

    let positionForCurrentSize () =
        let workArea = SystemParameters.WorkArea
        window.Left <- Math.Max(workArea.Left + 12.0, workArea.Right - window.Width - 24.0)
        window.Top <- Math.Max(workArea.Top + 12.0, workArea.Bottom - window.Height - 24.0)

    let expand () =
        let workArea = SystemParameters.WorkArea
        window.Width <- Math.Min(560.0, Math.Max(360.0, workArea.Width - 48.0))
        window.Height <- Math.Min(420.0, Math.Max(220.0, workArea.Height - 48.0))
        positionForCurrentSize ()
        expandedPanel.Visibility <- Visibility.Visible
        statusText.Text <- "Model chat ready"

    let collapse () =
        expandedPanel.Visibility <- Visibility.Collapsed
        let workArea = SystemParameters.WorkArea
        window.Width <- Math.Min(360.0, Math.Max(240.0, workArea.Width - 48.0))
        window.Height <- Math.Min(96.0, Math.Max(72.0, workArea.Height - 48.0))
        positionForCurrentSize ()
        statusText.Text <- "Click to open model chat"

    let onSystemParametersChanged (_: obj | null) (args: PropertyChangedEventArgs) =
        if String.Equals(args.PropertyName, nameof SystemParameters.WorkArea, StringComparison.Ordinal) then
            positionForCurrentSize ()

    let systemParametersChanged =
        PropertyChangedEventHandler(onSystemParametersChanged)

    let sendPrompt () =
        async {
            let prompt = promptText.Text.Trim()

            if String.IsNullOrWhiteSpace(prompt) then
                statusText.Text <- "Enter a prompt first"
            else
                let model = selectedModel ()
                statusText.Text <- $"Prompting {model}..."
                responseText.Text <- $"You: {prompt}{Environment.NewLine}{Environment.NewLine}"

                try
                    let! result = modelManager.RunPromptAsync(model, prompt) |> Async.AwaitTask
                    let cleanOutput = modelManager.CleanModelResponse(result.Output)

                    if not (String.IsNullOrWhiteSpace(result.Output)) then
                        responseText.AppendText($"Model ({model}):{Environment.NewLine}{cleanOutput}")

                    if not (String.IsNullOrWhiteSpace(result.Error)) then
                        responseText.AppendText($"{Environment.NewLine}{Environment.NewLine}{result.Error.Trim()}")

                    statusText.Text <-
                        if result.ExitCode = 0 then
                            "Response received"
                        else
                            $"Model exited {result.ExitCode}"
                with ex ->
                    statusText.Text <- "Prompt failed"
                    responseText.AppendText(ex.ToString())
        }

    let finishPipeline () =
        async {
            expand ()
            let model = selectedModel ()

            let prompt =
                "Review the current Paperboy pipeline idea and propose the next concrete offline step for delivering Foundry Local model bundles. Keep it brief and actionable."

            promptText.Text <- prompt
            statusText.Text <- "Finishing pipeline with local model..."

            try
                let! result = modelManager.RunPromptAsync(model, prompt) |> Async.AwaitTask
                responseText.Text <- modelManager.CleanModelResponse(result.Output)

                statusText.Text <-
                    if result.ExitCode = 0 then
                        "Pipeline suggestion ready"
                    else
                        $"Pipeline model exited {result.ExitCode}"
            with ex ->
                statusText.Text <- "Pipeline prompt failed"
                responseText.Text <- ex.ToString()
        }

    let showOrchestrators () =
        let endpoints = orchestrators.Discover()

        responseText.Text <-
            if endpoints.Length = 0 then
                "No local dayourbot or dlm-lib orchestrator endpoints were found."
            else
                endpoints
                |> Seq.map (fun endpoint -> $"{endpoint.Name} · {endpoint.Kind} · {endpoint.Path}")
                |> fun values -> String.Join(Environment.NewLine, values)

        statusText.Text <- $"{endpoints.Length} orchestrator endpoint(s)"

    new(addYumshot: unit -> unit) =
        WidgetWindow(PaperboyXaml.loadWindow "WidgetWindow.xaml", addYumshot)

    member _.Window = window

    member this.Initialize() =
        modelManager.Device <- "GPU"
        PaperboyXaml.onClick window "TileButton" (fun _ _ -> expand ())
        PaperboyXaml.onClick window "Close" (fun _ _ -> window.Hide())
        PaperboyXaml.onClick window "ShowOrchestrators" (fun _ _ -> showOrchestrators ())
        PaperboyXaml.onClick window "WidgetSendButton" (fun _ _ -> PaperboyXaml.start (sendPrompt ()))
        PaperboyXaml.onClick window "FinishPipeline" (fun _ _ -> PaperboyXaml.start (finishPipeline ()))
        PaperboyXaml.onClick window "Collapse" (fun _ _ -> collapse ())

        PaperboyXaml.onClick window "AddYumshot" (fun _ _ ->
            statusText.Text <- "Switch to your window within three seconds"
            addYumshot ())

        SystemParameters.StaticPropertyChanged.AddHandler(systemParametersChanged)

        window.Closed.Add(fun _ ->
            SystemParameters.StaticPropertyChanged.RemoveHandler(systemParametersChanged))

        positionForCurrentSize ()
        this
