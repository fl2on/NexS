[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Activar','Desactivar')][string]$Accion,
    [ValidateRange(1280,1500)][int]$MTU = 1420,
    [ValidateRange(0,10000)][int]$Mbps = 0,
    [switch]$PausarActualizaciones,
    [switch]$ReiniciarServicio
)
$ErrorActionPreference = 'Stop'
if ($ReiniciarServicio) {
    $routes = @(Get-NetRoute -InterfaceAlias NexS -ErrorAction Stop | Where-Object { $_.DestinationPrefix -in '0.0.0.0/1','128.0.0.0/1','::/1','8000::/1' })
    if ($routes.Count) { throw 'Hay una conexion activa. Desconecta el telefono antes de reiniciar el servicio.' }
}
$folder = Join-Path $env:ProgramData 'NexS'
New-Item -ItemType Directory -Path $folder -Force | Out-Null
$config = [ordered]@{
    Enabled = $Accion -eq 'Activar'
    MTU = $MTU
    Mbps = $Mbps
    PauseUpdates = $PausarActualizaciones.IsPresent
}
$path = Join-Path $folder 'mobile.json'
$temp = Join-Path $folder ([guid]::NewGuid().ToString() + '.tmp')
$config | ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding Ascii
if ([IO.File]::Exists($path)) {
    [IO.File]::Replace($temp, $path, (Join-Path $folder 'mobile.previous.json'))
} else {
    [IO.File]::Move($temp, $path)
}
if ($ReiniciarServicio) {
    Restart-Service -Name NexS -ErrorAction Stop
} else {
    Write-Output 'Perfil guardado. Se aplica al reiniciar el servicio NexS o Windows.'
}
