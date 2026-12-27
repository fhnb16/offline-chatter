param(
    [Parameter(Mandatory)] [string]$Exe,
    [Parameter(Mandatory)] [string]$Report
)
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Exe
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($file.FullName))
$resources = foreach ($name in $assembly.GetManifestResourceNames()) {
    $stream = $assembly.GetManifestResourceStream($name)
    try {
        $group = if ($name.StartsWith('ImageWeb.')) { 'ImageWeb' }
            elseif ($name.StartsWith('costura.')) { 'Bundled' }
            else { 'Resources' }
        [pscustomobject]@{ Component = $group; Resource = $name; Bytes = $stream.Length }
    }
    finally { $stream.Dispose() }
}
$bytes = ($resources | Measure-Object -Property Bytes -Sum).Sum
$web = ($resources | Where-Object Component -eq 'ImageWeb' | Measure-Object -Property Bytes -Sum).Sum
$rows = @([pscustomobject]@{ Component = 'Total'; Resource = $file.Name; Bytes = $file.Length }
    [pscustomobject]@{ Component = 'Code and PE overhead'; Resource = ''; Bytes = $file.Length - $bytes })
$rows += $resources | Sort-Object -Property Bytes -Descending
$options = @{}
if ($PSVersionTable.PSVersion.Major -lt 6) { $options.NoTypeInformation = $true }
$rows | Export-Csv -LiteralPath $Report -Encoding UTF8 @options
Write-Host ("{0:N2} MiB in {1}, {2:N1} KiB in ImageWeb. Size report in {3}" -f ($file.Length/1MB),$file.Name,($web/1KB),$Report)
