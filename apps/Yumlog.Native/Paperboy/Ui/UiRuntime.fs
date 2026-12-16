namespace Paperboy.Desktop

open System
open System.IO
open System.Windows
open System.Windows.Controls
open System.Windows.Markup
open System.Windows.Threading
open Paperboy.Desktop.Services

type IPaperboyShell =
    abstract Dispatcher: Dispatcher
    abstract ShowPaperboyWindow: unit -> unit
    abstract ShowWidgetWindow: unit -> unit
    abstract AddYumshotToBundle: unit -> unit
    abstract ShutdownApplication: unit -> unit

module PaperboyXaml =
    let private resourceRoot =
        Path.Combine(AppContext.BaseDirectory, "Paperboy", "Ui")

    let path fileName =
        Path.Combine(resourceRoot, fileName)

    let load (fileName: string) =
        let xamlPath = path fileName

        if not (File.Exists(xamlPath)) then
            raise (FileNotFoundException("Paperboy UI resource was not found.", xamlPath))

        use stream = File.OpenRead(xamlPath)
        let context = ParserContext()
        context.BaseUri <- Uri(xamlPath, UriKind.Absolute)
        XamlReader.Load(stream, context)

    let loadWindow fileName =
        load fileName :?> Window

    let loadResources fileName =
        load fileName :?> ResourceDictionary

    let find<'T when 'T :> DependencyObject> (owner: FrameworkElement) name =
        match owner.FindName(name) with
        | null -> raise (InvalidOperationException($"Named Paperboy control '{name}' was not found."))
        | :? 'T as value -> value
        | value ->
            raise (
                InvalidOperationException(
                    $"Named Paperboy control '{name}' has type {value.GetType().FullName}, not {typeof<'T>.FullName}."
                )
            )

    let onClick owner name (handler: Button -> RoutedEventArgs -> unit) =
        let button = find<Button> owner name
        button.Click.Add(fun args -> handler button args)

    let start (work: Async<unit>) =
        Async.StartImmediate(work)

    let tryGetSelectedText (combo: ComboBox) =
        match combo.SelectedItem with
        | :? ComboBoxItem as item ->
            match item.Content with
            | :? string as value -> Some value
            | value when not (isNull value) ->
                match value.ToString() with
                | null -> None
                | text -> Some text
            | _ -> None
        | _ -> None

    let requireTag (sender: obj) =
        match sender with
        | :? FrameworkElement as element ->
            match element.Tag with
            | :? string as value ->
                if String.IsNullOrWhiteSpace(value) then
                    raise (InvalidOperationException("Model action is missing a model alias."))

                value
            | _ -> raise (InvalidOperationException("Model action is missing a model alias."))
        | _ -> raise (InvalidOperationException("Model action is missing a model alias."))

    let createFoundryOptions
        (endpoint: Uri)
        (model: string)
        (includeImages: bool)
        (sampleVideo: bool)
        (maxImageBytes: int)
        : FoundryPipelineOptions
        =
        { Endpoint = endpoint
          Model = model
          IncludeImageContent = includeImages
          SampleVideoFrames = sampleVideo
          MaxImageBytes = maxImageBytes }
