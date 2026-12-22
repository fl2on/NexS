# Builds dist/NexS.msi: everything NexS needs (the .NET runtime included) in one installer.
#   ./installer/build.ps1 [-Data <folder with the APK, block lists and cdn>] [-OutDir dist] [-Fast]
# -Fast skips compression (test builds). Needs PowerShell 7, the .NET 10 SDK and Go. Never touches the running NexS: it builds in obj/msi.
param([string]$Data = "$PSScriptRoot/../dist", [string]$OutDir = "$PSScriptRoot/../dist", [switch]$Fast)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$payload = Join-Path $root 'obj/msi/payload'
function Invoke-Tool([string]$exe) { & $exe @args; if ($LASTEXITCODE) { throw "$exe falló ($LASTEXITCODE)" } }

if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
New-Item -ItemType Directory -Force $payload, $OutDir | Out-Null

# Keep MSI build numbers increasing after the first 12 commits were consolidated into one.
$phone = [int](Get-Content (Join-Path $Data 'NexS-Android.version'))
$buildNumber = 11 + [int](git -C $root rev-list --count HEAD)
$version = "0.$phone.$buildNumber"

Invoke-Tool dotnet publish "$root/NexS.csproj" -c Release -r win-x64 --self-contained '-p:PublishSingleFile=true' '-p:DebugType=none' `
    '-p:SatelliteResourceLanguages=es' "-p:Version=$version" -o $payload
Push-Location "$root/tun"
try { Invoke-Tool go build -trimpath -ldflags '-s -w -H windowsgui' -o "$payload/nexs-tun.exe" . } finally { Pop-Location }

# Named one by one: leftovers in dist (.old, .pdb…) must never reach the installer.
foreach ($item in 'NexS-Android.apk', 'NexS-Android.version', 'blocklist.txt', 'phishing.txt', 'wintun.dll', 'wintun-LICENSE.txt', 'cdn') {
    Copy-Item (Join-Path $Data $item) $payload -Recurse
}
Copy-Item "$root/third-party-fluent-icons-LICENSE.txt" $payload
if ((Get-AuthenticodeSignature "$payload/wintun.dll").Status -ne 'Valid') { throw 'wintun.dll no tiene una firma válida.' }

Invoke-Tool dotnet build "$PSScriptRoot/NexS.wixproj" -c Release "-p:NexSVersion=$version" "-p:Payload=$payload" "-p:Compression=$($Fast ? 'none' : 'high')" -o "$root/obj/msi/out"
$msi = Get-ChildItem "$root/obj/msi/out" -Recurse -Filter NexS.msi | Select-Object -First 1
Copy-Item $msi (Join-Path $OutDir 'NexS.msi') -Force
"NexS $version → $(Join-Path $OutDir 'NexS.msi') ({0:N0} MB)" -f ($msi.Length / 1MB)
