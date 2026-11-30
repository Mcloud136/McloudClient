param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "gui\McloudClient\McloudClient.csproj"
$version = (Select-Xml -Path $project -XPath "//Version").Node.InnerText
if ([string]::IsNullOrWhiteSpace($version)) { throw "Unable to read product version" }

$payload = Join-Path $root "target\release\winui-payload"
$installerDir = Join-Path $root "target\installer"
$coreArchive = Join-Path $installerDir "McloudClient-Core-$version-win64.zip"
$installer = Join-Path $installerDir "McloudClient-Setup-$version.exe"
$sums = Join-Path $installerDir "SHA256SUMS.txt"

Push-Location $root
try {
    cargo fmt --all -- --check
    if ($LASTEXITCODE -ne 0) { throw "cargo fmt failed" }
    cargo clippy --workspace --all-targets -- -D warnings
    if ($LASTEXITCODE -ne 0) { throw "cargo clippy failed" }
    cargo test --workspace
    if ($LASTEXITCODE -ne 0) { throw "cargo test failed" }
    dotnet test "tests\Panel.Tests\Panel.Tests.csproj" --configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw "Panel.Tests failed" }

    cargo build --release -p client-core
    if ($LASTEXITCODE -ne 0) { throw "client-core release build failed" }

    if (Test-Path $payload) { Remove-Item -Recurse -Force $payload }
    New-Item -ItemType Directory -Path $payload | Out-Null
    dotnet publish $project --configuration $Configuration --runtime win-x64 --self-contained true `
        -p:Platform=x64 -p:Version=$version --output $payload
    if ($LASTEXITCODE -ne 0) { throw "WinUI publish failed" }

    $winuiBuild = Join-Path $root "gui\McloudClient\bin\x64\$Configuration\net10.0-windows10.0.26100.0\win-x64"
    Get-ChildItem -Path $winuiBuild -Recurse -Include *.xbf,*.pri | ForEach-Object {
        $relative = $_.FullName.Substring($winuiBuild.Length + 1)
        $destination = Join-Path $payload $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        Copy-Item $_.FullName $destination
    }

    Copy-Item "target\release\client-core.exe" (Join-Path $payload "client-core.exe")
    Copy-Item "LICENSE" (Join-Path $payload "LICENSE")
    Copy-Item "gui\McloudClient\Assets\icon.ico" (Join-Path $payload "icon.ico")

    if (!(Test-Path (Join-Path $payload "client-core.exe"))) { throw "client-core.exe missing from payload" }
    if (!(Test-Path (Join-Path $payload "McloudClient.exe"))) { throw "McloudClient.exe missing from payload" }

    New-Item -ItemType Directory -Path $installerDir -Force | Out-Null
    $env:MSYS2_ARG_CONV_EXCL = "*"
    & "C:\Program Files (x86)\NSIS\makensis.exe" /V2 "/DVERSION=$version" "$PSScriptRoot\installer.nsi"
    if ($LASTEXITCODE -ne 0) { throw "NSIS build failed" }

    $coreStage = Join-Path $root "target\release\core-archive"
    if (Test-Path $coreStage) { Remove-Item -Recurse -Force $coreStage }
    New-Item -ItemType Directory -Path $coreStage | Out-Null
    Copy-Item "target\release\client-core.exe" (Join-Path $coreStage "client-core.exe")
    Copy-Item "LICENSE" (Join-Path $coreStage "LICENSE")
    $coreHash = (Get-FileHash "target\release\client-core.exe" -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -Path (Join-Path $coreStage "SHA256SUMS.txt") -Value "$coreHash  client-core.exe" -Encoding ascii
    if (Test-Path $coreArchive) { Remove-Item -Force $coreArchive }
    Compress-Archive -Path (Join-Path $coreStage "*") -DestinationPath $coreArchive

    $lines = @(
        "$((Get-FileHash $installer -Algorithm SHA256).Hash.ToLowerInvariant())  $(Split-Path -Leaf $installer)",
        "$((Get-FileHash $coreArchive -Algorithm SHA256).Hash.ToLowerInvariant())  $(Split-Path -Leaf $coreArchive)"
    )
    Set-Content -Path $sums -Value $lines -Encoding ascii

    Write-Output "VERSION=$version"
    Write-Output "INSTALLER=$installer"
    Write-Output "CORE_ARCHIVE=$coreArchive"
    Get-Content $sums
}
finally {
    Pop-Location
}
