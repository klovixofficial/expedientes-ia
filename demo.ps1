<#
.SYNOPSIS
    Envía tres documentos de ejemplo (ficticios) a la ingesta y muestra en qué estado acaban.

.DESCRIPTION
    Requiere los servicios en marcha (.\ejecutar.ps1). Uno es claro (factura), otro también
    (reclamación de la Seguridad Social) y el tercero es ambiguo, así que debe acabar en
    revisión humana y generar un aviso. Muestra también el cliente y la fecha límite que
    obtuvieron las herramientas, y qué herramientas se usaron.
#>
[CmdletBinding()]
param(
    [string]$UrlIngesta = 'http://127.0.0.1:5101',
    [string]$UrlAvisos = 'http://127.0.0.1:5103',
    [int]$PlazoSegundos = 30
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$documentos = @(
    @{
        nombreFichero = 'factura-ejemplo.txt'
        texto = "FACTURA n.º F-2026-0001`nEmisor: Empresa Ficticia de Ejemplo S.L. - CIF B00000000`nFecha de emisión: 15/11/2026`nBase imponible: 1.000,00 €`nIVA (21 %): 210,00 €`nTotal factura: 1.210,00 €`nVencimiento: 15/12/2026"
    }
    @{
        nombreFichero = 'reclamacion-tgss-ejemplo.txt'
        texto = "TESORERÍA GENERAL DE LA SEGURIDAD SOCIAL (TGSS)`nReclamación de deuda por cotización del mes de octubre (destinatario ficticio).`nDe no abonarse, se dictará providencia de apremio.`nImporte pendiente: 845,30 €`nFecha: 02/12/2026"
    }
    @{
        nombreFichero = 'escrito-ambiguo.txt'
        texto = 'Escrito relativo al contrato y a la cotización del trimestre.'
    }
)

$enviados = @()
foreach ($documento in $documentos) {
    $cuerpo = [System.Text.Encoding]::UTF8.GetBytes(($documento | ConvertTo-Json -Compress))
    $respuesta = Invoke-WebRequest -UseBasicParsing -Method Post -Uri "$UrlIngesta/documentos" `
        -Body $cuerpo -ContentType 'application/json; charset=utf-8'
    $alta = [System.Text.Encoding]::UTF8.GetString($respuesta.RawContentStream.ToArray()) | ConvertFrom-Json
    Write-Host ("POST /documentos -> {0}  Location: {1}" -f $respuesta.StatusCode, $respuesta.Headers['Location'])
    $enviados += [pscustomobject]@{ Fichero = $documento.nombreFichero; Id = $alta.id }
}

Write-Host ''
Write-Host 'Esperando a que se clasifiquen...'
$limite = (Get-Date).AddSeconds($PlazoSegundos)
do {
    $estados = foreach ($enviado in $enviados) {
        Invoke-RestMethod -Uri "$UrlIngesta/documentos/$($enviado.Id)"
    }
    $pendientes = @($estados | Where-Object { $_.estado -eq 'Recibido' })
    if ($pendientes.Count -eq 0) { break }
    Start-Sleep -Milliseconds 300
} while ((Get-Date) -lt $limite)

$estados | ForEach-Object {
    [pscustomobject]@{
        Fichero   = $_.nombreFichero
        Estado    = $_.estado
        Categoria = $_.categoria
        Confianza = $_.confianza
        Importe   = if ($_.campos) { $_.campos.importe } else { $null }
        Cliente   = if ($_.cliente) { $_.cliente.codigo } else { $null }
        Limite    = $_.fechaLimite
        Herramientas = if ($_.traza) { (@($_.traza) | ForEach-Object { $_.herramienta }) -join ', ' } else { $null }
    }
} | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

$ids = $enviados | ForEach-Object { $_.Id }
# Los avisos los genera otro proceso a su ritmo: se espera, con plazo, a que lleguen los que tocan.
$esperados = @($estados | Where-Object { $_.estado -in 'EnRevisionHumana', 'Fallido' }).Count
$limiteAvisos = (Get-Date).AddSeconds(10)
do {
    $avisos = @(Invoke-RestMethod -Uri "$UrlAvisos/avisos" | ForEach-Object { $_ } | Where-Object { $ids -contains $_.documentoId })
    if ($avisos.Count -ge $esperados) { break }
    Start-Sleep -Milliseconds 300
} while ((Get-Date) -lt $limiteAvisos)
Write-Host "Avisos generados para estos documentos: $($avisos.Count)"
$avisos | ForEach-Object {
    [pscustomobject]@{ Tipo = $_.tipo; Documento = $_.documentoId; Motivo = $_.motivo }
} | Format-Table -AutoSize -Wrap | Out-String -Width 200 | Write-Host

if ($pendientes.Count -gt 0) {
    throw "$($pendientes.Count) documento(s) seguían en Recibido tras $PlazoSegundos s."
}
