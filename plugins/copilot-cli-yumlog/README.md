# Yumlog Copilot CLI plugin

This plugin connects GitHub Copilot CLI to the Yumlog.Native packaged Streamable
MCP host on the local loopback interface.

```powershell
copilot --plugin-dir ".\plugins\copilot-cli-yumlog" plugin list
```

Run the command from the repository root. The plugin connects to
`http://127.0.0.1:5118/mcp`. If you already configured `yumlog` in
`$HOME\.copilot\mcp-config.json`, avoid registering the server twice.

To check an installation that uses the Yumlog APIM Windows service, run

```powershell
Get-Service Yumlog.APIM.Service
```

When the service requires authentication, set `YUMLOG_APIM_API_KEY` in the
client environment. Keep the key out of the repository.
