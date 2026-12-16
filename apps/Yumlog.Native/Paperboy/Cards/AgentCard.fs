namespace Paperboy.Desktop.Cards

open System.Windows

[<AbstractClass; Sealed>]
type AgentCard private () =
    static let idProperty =
        DependencyProperty.RegisterAttached("Id", typeof<string>, typeof<AgentCard>, PropertyMetadata(""))

    static let roleProperty =
        DependencyProperty.RegisterAttached("Role", typeof<string>, typeof<AgentCard>, PropertyMetadata(""))

    static let actionProperty =
        DependencyProperty.RegisterAttached("Action", typeof<string>, typeof<AgentCard>, PropertyMetadata(""))

    static member IdProperty = idProperty
    static member RoleProperty = roleProperty
    static member ActionProperty = actionProperty

    static member SetId(element: DependencyObject, value: string) =
        element.SetValue(idProperty, value)

    static member GetId(element: DependencyObject) =
        element.GetValue(idProperty) :?> string

    static member SetRole(element: DependencyObject, value: string) =
        element.SetValue(roleProperty, value)

    static member GetRole(element: DependencyObject) =
        element.GetValue(roleProperty) :?> string

    static member SetAction(element: DependencyObject, value: string) =
        element.SetValue(actionProperty, value)

    static member GetAction(element: DependencyObject) =
        element.GetValue(actionProperty) :?> string
