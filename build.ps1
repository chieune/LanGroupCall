# Dựng Server + Client (+ chạy SelfCheck nếu truyền -Test) vào thư mục build\.
# Cần .NET SDK 8 (chỉ trên máy build); máy đích chỉ cần .NET Framework 4.6.2+.
param([switch]$Test)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$build = Join-Path $root 'build'

Write-Host '== Build Shared/Server =='
& dotnet build (Join-Path $root 'src\Server\Server.csproj') -c Release -o (Join-Path $build 'Server') --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '== Build Client =='
& dotnet build (Join-Path $root 'src\Client\Client.csproj') -c Release -o (Join-Path $build 'Client') --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($Test) {
    Write-Host '== Build SelfCheck =='
    & dotnet build (Join-Path $root 'tests\SelfCheck\SelfCheck.csproj') -c Release -o (Join-Path $build 'SelfCheck') --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host '== Chay SelfCheck (dung cong 47800/47801) =='
    & (Join-Path $build 'SelfCheck\LanGroupCall.SelfCheck.exe')
    exit $LASTEXITCODE
}

Write-Host ''
Write-Host 'Xong. Chay:  run-server.bat  va  run-client.bat'
