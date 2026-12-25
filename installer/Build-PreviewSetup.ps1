#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [ValidateSet('2020', '2022')]
    [string]$AutoCADYear,

    [Parameter(Mandatory)]
    [string]$Payload,

    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'bin')
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$payloadFile = Get-Item -LiteralPath $Payload
$expectedSdk = @{ '2020' = [version]'23.1.0.0'; '2022' = [version]'24.1.0.0' }[$AutoCADYear]
$assembly = [Reflection.AssemblyName]::GetAssemblyName($payloadFile.FullName)
if ($assembly.Name -ne 'FacadePanels' -or $assembly.Version -ne [version]'1.2.18.0') {
    throw 'Expected the MoonCAD 1.2.18 FacadePanels.dll payload.'
}

$stream = $payloadFile.OpenRead()
try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        if ($pe.PEHeaders.CoffHeader.Machine -ne 'Amd64') { throw 'Expected an x64 payload.' }
        $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $core = foreach ($handle in $metadata.AssemblyReferences) {
            $reference = $metadata.GetAssemblyReference($handle)
            if ($metadata.GetString($reference.Name) -eq 'AcCoreMgd') { $reference.Version }
        }
        if ($core -ne $expectedSdk) { throw "The payload must reference the AutoCAD $AutoCADYear SDK." }
    } finally { $pe.Dispose() }
} finally { $stream.Dispose() }

$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'The Windows .NET Framework C# compiler was not found.' }
$outputFolder = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))
$output = Join-Path $outputFolder.FullName "MoonCAD-1.2.18-Setup-AutoCAD-$AutoCADYear-Preview.exe"
$source = Join-Path $PSScriptRoot 'MoonCadSetup.cs'
$license = Join-Path $repository 'LICENSE'
$commandsPath = Join-Path $outputFolder.FullName ([Guid]::NewGuid().ToString('N') + '.tmp')
try {
    $commands = Get-ChildItem -LiteralPath (Join-Path $repository 'src/FacadePanels') -File -Filter '*.cs' |
        Where-Object Name -NE 'MoonCadUninstall.cs' |
        Select-String -Pattern '\[CommandMethod\("([A-Z0-9]+)"' -AllMatches |
        ForEach-Object { $_.Matches | ForEach-Object { $_.Groups[1].Value } } |
        Sort-Object -Unique
    if ('FPRIBBON' -notin $commands) { throw 'The command list does not contain FPRIBBON.' }
    Set-Content -LiteralPath $commandsPath -Value $commands -Encoding utf8
    $compilerOptions = @(
        '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/debug-', '/codepage:65001'
        "/define:AUTOCAD$AutoCADYear", "/out:$output", '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll'
        "/resource:$($payloadFile.FullName),MoonCAD.Payload", "/resource:$commandsPath,MoonCAD.Commands"
        "/resource:$license,MoonCAD.License", $source
    )
    & $compiler @compilerOptions
    if ($LASTEXITCODE -ne 0) { throw "Setup compilation failed with exit code $LASTEXITCODE." }
    Get-Item -LiteralPath $output
} finally {
    if (Test-Path -LiteralPath $commandsPath) { Remove-Item -LiteralPath $commandsPath }
}
