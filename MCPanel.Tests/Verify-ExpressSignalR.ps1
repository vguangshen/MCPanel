# Local ASP.NET Core SignalR fixture for the .NET Framework proxy.
$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) ('mcgo-hub-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$previous = $env:MCPANEL_SIGNALR_TEST_HOST
try {
    Set-Content -LiteralPath (Join-Path $work 'Fixture.csproj') -Value '<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>'
    Set-Content -LiteralPath (Join-Path $work 'Program.cs') -Value @'
using Microsoft.AspNetCore.SignalR;
var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddSignalR(options => {
    options.KeepAliveInterval = TimeSpan.FromMinutes(2);
    options.ClientTimeoutInterval = TimeSpan.FromMinutes(3);
});
var app = builder.Build();
app.MapHub<Echo>("/hub");
app.MapGet("/", () => "ready");
app.Run();
public class Echo : Hub { public string Ping(string value) => value; }
'@
    dotnet build (Join-Path $work 'Fixture.csproj') -c Release
    if ($LASTEXITCODE) { throw "SignalR build failed" }
    $env:MCPANEL_SIGNALR_TEST_HOST = Join-Path $work 'bin\Release\net10.0\Fixture.dll'
    dotnet test (Join-Path $PSScriptRoot 'MCPanel.Tests.csproj') --filter FullyQualifiedName~RealSignalRHub --no-restore
    if ($LASTEXITCODE) { throw "SignalR test failed" }
} finally {
    $env:MCPANEL_SIGNALR_TEST_HOST = $previous
    if ((Split-Path $work -Leaf) -match '^mcgo-hub-[0-9a-f]{32}$') { Remove-Item -LiteralPath $work -Recurse -Force }
}
