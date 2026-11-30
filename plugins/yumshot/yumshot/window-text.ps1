param([long]$WindowHandle)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName UIAutomationClient
$root = [Windows.Automation.AutomationElement]::FromHandle([IntPtr]$WindowHandle)
$walker = [Windows.Automation.TreeWalker]::ControlViewWalker
$queue = [Collections.Generic.Queue[Windows.Automation.AutomationElement]]::new()
$queue.Enqueue($root)
$seen = [Collections.Generic.HashSet[string]]::new()
$buffer = [Text.StringBuilder]::new()
$visited = 0
while ($queue.Count -and $visited -lt 1000 -and $buffer.Length -lt 40000) {
    $node = $queue.Dequeue()
    $visited++
    try {
        if ($node.Current.IsPassword) { continue }
        $pattern = $null
        $value = $null
        if ($node.TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern, [ref]$pattern)) {
            $value = $pattern.DocumentRange.GetText(40000 - $buffer.Length)
        } elseif ($node.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
            $value = $pattern.Current.Value
        }
        foreach ($line in @($node.Current.Name, $value)) {
            if ($line -and $seen.Add($line)) {
                [void]$buffer.AppendLine($line.Substring(0, [Math]::Min($line.Length, 40000 - $buffer.Length)))
                if ($buffer.Length -ge 40000) { break }
            }
        }
        $child = $walker.GetFirstChild($node)
        while ($child -and ($queue.Count + $visited) -lt 1000) {
            $queue.Enqueue($child)
            $child = $walker.GetNextSibling($child)
        }
    } catch [Windows.Automation.ElementNotAvailableException] { continue }
}
[Console]::Write($buffer.ToString())
