$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
Push-Location $Root
try {
    Write-Host "Building NexaLink Windows Host (Release, win-x64)..."
    dotnet publish "WindowsHost\NexaLink.WindowsHost.csproj" -c Release -r win-x64 --self-contained false -o "publish\WindowsHost"
    Write-Host "Building NexaLink ConnectivityPoC (Release, win-x64)..."
    dotnet publish "ConnectivityPoc\NexaLink.ConnectivityPoc.csproj" -c Release -r win-x64 --self-contained false -o "publish\ConnectivityPoc"
    Write-Host "Done! Output in publish\"
} finally {
    Pop-Location
}
