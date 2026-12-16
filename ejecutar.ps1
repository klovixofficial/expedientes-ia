<#
.SYNOPSIS
    Compila la solución y levanta en local los cuatro procesos de Expedientes IA:
    el buzón y los servicios de ingesta, clasificación y avisos.

.DESCRIPTION
    Buzón (5100), Ingesta (5101), Clasificador (5102) y Avisos (5103), cada uno en su proceso,
    con sus datos en .\datos\<servicio> y su log en .\datos\logs\<servicio>.log.
    Los identificadores de proceso quedan en .\datos\procesos.json para poder pararlos.

.PARAMETER ConIA
    Usa Claude si existe la variable ANTHROPIC_API_KEY. Sin este interruptor se usa siempre el
    clasificador por reglas, aunque la variable exista: nada gasta API de pago sin pedirlo.

.PARAMETER Detener
    Para los procesos lanzados por una ejecución anterior y sale.

.EXAMPLE
    .\ejecutar.ps1            # arranca sin IA (reglas)
    .\ejecutar.ps1 -ConIA     # arranca con Claude, si hay clave
    .\ejecutar.ps1 -Detener   # lo para todo
#>
[CmdletBinding()]
param(
    [switch]$ConIA,
    [switch]$Detener
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$raiz = $PSScriptRoot
$datos = Join-Path $raiz 'datos'
$logs = Join-Path $datos 'logs'
$ficheroProcesos = Join-Path $datos 'procesos.json'
$dotnet = if (Test-Path 'C:\Program Files\dotnet\dotnet.exe') { 'C:\Program Files\dotnet\dotnet.exe' } else { 'dotnet' }

$servicios = @(
    @{ Nombre = 'buzon';        Proyecto = 'Expedientes.Buzon';        Puerto = 5100 }
    @{ Nombre = 'ingesta';      Proyecto = 'Expedientes.Ingesta';      Puerto = 5101 }
    @{ Nombre = 'clasificador'; Proyecto = 'Expedientes.Clasificador'; Puerto = 5102 }
    @{ Nombre = 'avisos';       Proyecto = 'Expedientes.Avisos';       Puerto = 5103 }
)

function Stop-Servicios {
    if (-not (Test-Path $ficheroProcesos)) {
        Write-Host 'No hay procesos registrados.'
        return
    }

    foreach ($registro in (Get-Content $ficheroProcesos -Raw | ConvertFrom-Json)) {
        $proceso = Get-Process -Id $registro.Pid -ErrorAction SilentlyContinue
        if ($proceso -and $proceso.ProcessName -eq 'dotnet') {
            Stop-Process -Id $registro.Pid -Force
            Write-Host "Parado $($registro.Nombre) (PID $($registro.Pid))"
        }
    }

    Remove-Item $ficheroProcesos
}

function Test-PuertoLibre([int]$Puerto) {
    $escucha = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Puerto)
    try {
        $escucha.Start()
        return $true
    }
    catch {
        return $false
    }
    finally {
        $escucha.Stop()
    }
}

function Wait-Salud([string]$Url, [System.Diagnostics.Process]$Proceso, [string]$Log) {
    $limite = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $limite) {
        if ($Proceso.HasExited) {
            throw "El proceso terminó al arrancar. Últimas líneas de $Log`n$((Get-Content $Log -Tail 20) -join "`n")"
        }
        try {
            $null = Invoke-RestMethod -Uri "$Url/salud" -TimeoutSec 2
            return
        }
        catch {
            Start-Sleep -Milliseconds 250
        }
    }
    throw "Sin respuesta de $Url/salud en 30 s. Revisa $Log"
}

if ($Detener) {
    Stop-Servicios
    return
}

if (Test-Path $ficheroProcesos) {
    Stop-Servicios
}

$ocupados = $servicios | Where-Object { -not (Test-PuertoLibre $_.Puerto) }
if ($ocupados) {
    throw "Puertos ocupados: $(($ocupados | ForEach-Object { $_.Puerto }) -join ', '). Para lo que los use y vuelve a intentarlo."
}

Write-Host 'Compilando (Release)...'
& $dotnet build (Join-Path $raiz 'Expedientes.slnx') -c Release -warnaserror --nologo -v quiet
if ($LASTEXITCODE -ne 0) {
    throw 'La compilación ha fallado.'
}

New-Item -ItemType Directory -Force $logs | Out-Null

$usaClaude = $ConIA -and -not [string]::IsNullOrWhiteSpace($env:ANTHROPIC_API_KEY)
if ($ConIA -and -not $usaClaude) {
    Write-Warning 'Se pidió -ConIA pero no hay ANTHROPIC_API_KEY: se usa el clasificador por reglas.'
}

# Las variables se ponen en esta sesión solo para heredarlas los procesos hijos y se restauran al final.
$nombresVariables = 'Servicio__Url', 'Servicio__CarpetaDatos', 'Buzon__Url', 'ANTHROPIC_API_KEY'
$copia = @{}
foreach ($nombre in $nombresVariables) {
    $copia[$nombre] = [Environment]::GetEnvironmentVariable($nombre, 'Process')
}

$lanzados = @()
try {
    if (-not $usaClaude) {
        [Environment]::SetEnvironmentVariable('ANTHROPIC_API_KEY', $null, 'Process')
    }
    [Environment]::SetEnvironmentVariable('Buzon__Url', 'http://127.0.0.1:5100/', 'Process')

    foreach ($servicio in $servicios) {
        $url = "http://127.0.0.1:$($servicio.Puerto)"
        [Environment]::SetEnvironmentVariable('Servicio__Url', $url, 'Process')
        [Environment]::SetEnvironmentVariable('Servicio__CarpetaDatos', (Join-Path $datos $servicio.Nombre), 'Process')

        $carpetaBinarios = Join-Path $raiz "src\$($servicio.Proyecto)\bin\Release\net10.0"
        $dll = Join-Path $carpetaBinarios "$($servicio.Proyecto).dll"
        $log = Join-Path $logs "$($servicio.Nombre).log"
        $proceso = Start-Process -FilePath $dotnet -ArgumentList "`"$dll`"" -WorkingDirectory $carpetaBinarios `
            -RedirectStandardOutput $log -RedirectStandardError (Join-Path $logs "$($servicio.Nombre).err.log") `
            -WindowStyle Hidden -PassThru

        $lanzados += [pscustomobject]@{ Nombre = $servicio.Nombre; Pid = $proceso.Id; Url = $url }
        $lanzados | ConvertTo-Json | Set-Content -Path $ficheroProcesos -Encoding UTF8
        Wait-Salud -Url $url -Proceso $proceso -Log $log
        Write-Host ("  {0,-13} {1}  (PID {2})" -f $servicio.Nombre, $url, $proceso.Id)
    }
}
catch {
    Write-Warning "Fallo al arrancar: $_"
    Stop-Servicios
    throw
}
finally {
    foreach ($nombre in $nombresVariables) {
        [Environment]::SetEnvironmentVariable($nombre, $copia[$nombre], 'Process')
    }
}

$modo = if ($usaClaude) { 'Claude (API de Anthropic)' } else { 'reglas, sin IA ni red' }
Write-Host ''
Write-Host "Todo en marcha. Clasificador: $modo."
Write-Host 'Prueba:  .\demo.ps1        Parar:  .\ejecutar.ps1 -Detener'
