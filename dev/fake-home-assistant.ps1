<#
.SYNOPSIS
    Stand-in for a Home Assistant webhook, for testing the player's lights calls without Home Assistant.

.DESCRIPTION
    Listens on http://localhost:<Port>/ and prints (and optionally logs) every POST body, e.g.
    {"state":"playing","source":"hs-karaoke"}. Point the server's home_assistant.webhook_url setting at
    http://localhost:8099/api/webhook/test. Stop with Ctrl+C.
#>
param(
    [int] $Port = 8099,
    [string] $Log
)

$listener = [System.Net.HttpListener]::new()
$listener.Prefixes.Add("http://localhost:$Port/")
$listener.Start()
Write-Host "Fake Home Assistant listening on http://localhost:$Port/ (Ctrl+C to stop)"
try {
    while ($listener.IsListening) {
        $ctx = $listener.GetContext()
        $body = [System.IO.StreamReader]::new($ctx.Request.InputStream).ReadToEnd()
        $line = "{0:HH:mm:ss} {1} {2}" -f (Get-Date), $ctx.Request.Url.AbsolutePath, $body
        Write-Host $line
        if ($Log) { Add-Content -Path $Log -Value $line }
        $ctx.Response.StatusCode = 200
        $ctx.Response.Close()
    }
}
finally {
    $listener.Stop()
}
