#Requires -RunAsAdministrator
param([switch]$Disable)

$ErrorActionPreference = 'Stop'
$version = '1.2.10'
$appName = 'FacadePanels'
$source = Join-Path $PSScriptRoot 'FacadePanels.dll'
$programFiles = $env:ProgramW6432
if (!$programFiles) { $programFiles = [Environment]::GetFolderPath('ProgramFiles') }
$pluginRoot = Join-Path $programFiles 'Autodesk\FacadePanels'
$destination = Join-Path $pluginRoot $version
$loader = Join-Path $destination 'FacadePanels.dll'
$autoCadKey = 'SOFTWARE\Autodesk\AutoCAD\R25.0'
$commands = @(
    'FPALIGN', 'FPALIGNEDTOP', 'FPALPHA', 'FPCOPYAXIS', 'FPCROPTOGGLE', 'FPCUT',
    'FPDATUM', 'FPFLIP', 'FPFOCUS', 'FPFRAGMENTVIS', 'FPGITHUB', 'FPGUIDE',
    'FPLANGUAGE', 'FPLAYOUT', 'FPLOD', 'FPONEVIEW', 'FPOPENING', 'FPPALTOGGLE',
    'FPPANEL', 'FPPLANDOOR', 'FPPLANSTAIR', 'FPPLANWINDOW', 'FPPOSIZE', 'FPPROJECT',
    'FPRESTORE', 'FPRIBBON', 'FPROOM', 'FPROOMFIT', 'FPSAVEVIEW', 'FPSECPANEL',
    'FPSECTION', 'FPSECTIONAREA', 'FPSECTIONLINE', 'FPSLICE', 'FPSTYLE', 'FPTOP',
    'FPTRACE', 'FPUNFOLD', 'FPUNFOLDADDZONE', 'FPUNFOLDEND', 'FPUNFOLDGAP',
    'FPUNFOLDGUIDES', 'FPUNFOLDMAP', 'FPUNFOLDPANEL', 'FPUNFOLDREFRESHZONES',
    'FPUNFOLDSHOW', 'FPUNFOLDVIEW', 'FPUNFOLDZONE', 'FPUPDATES', 'FPVIEWS'
)

if (Get-Process -Name 'acad' -ErrorAction SilentlyContinue) {
    throw 'Close AutoCAD before changing the MoonCAD installation.'
}

if (!$Disable) {
    if (!(Test-Path -LiteralPath $source -PathType Leaf)) {
        throw 'Extract the ZIP. Keep FacadePanels.dll alongside Install.ps1.'
    }
    if ([Reflection.AssemblyName]::GetAssemblyName($source).Version -ne [version]"$version.0") {
        throw "Expected the MoonCAD $version DLL from the release."
    }
}

$registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
    [Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)

try {
    $release = $registry.OpenSubKey($autoCadKey)
    if (!$release) { throw 'AutoCAD 2025 x64 was not found.' }
    try { $products = @($release.GetSubKeyNames() | Where-Object { $_ -match '^ACAD-8101(?::[0-9A-F]+)?$' }) }
    finally { $release.Dispose() }
    if (!$products.Count) { throw 'Full AutoCAD 2025 x64 is required.' }

    foreach ($product in $products) {
        $entry = $registry.OpenSubKey("$autoCadKey\$product\Applications\$appName")
        if (!$entry) { continue }
        try {
            $existingLoader = $entry.GetValue('LOADER') -as [string]
            if ([string]::IsNullOrWhiteSpace($existingLoader) -or
                ![IO.Path]::IsPathRooted($existingLoader) -or
                ![IO.Path]::GetFullPath($existingLoader).StartsWith("$pluginRoot\", [StringComparison]::OrdinalIgnoreCase) -or
                [IO.Path]::GetFileName($existingLoader) -ne 'FacadePanels.dll') {
                throw 'An unrelated AutoCAD entry uses the FacadePanels registration name.'
            }
        }
        finally { $entry.Dispose() }
    }

    if (!$Disable) {
        [void][IO.Directory]::CreateDirectory($destination)
        $temporary = Join-Path $destination ('MoonCAD-' + [guid]::NewGuid().ToString('N') + '.tmp')
        try {
            [IO.File]::Copy($source, $temporary)
            if ([IO.File]::Exists($loader)) {
                $backup = "$temporary.bak"
                [IO.File]::Replace($temporary, $loader, $backup)
                [IO.File]::Delete($backup)
            }
            else { [IO.File]::Move($temporary, $loader) }
        }
        finally { [IO.File]::Delete($temporary) }
    }

    foreach ($product in $products) {
        $location = "$autoCadKey\$product\Applications"
        $applications = if ($Disable) { $registry.OpenSubKey($location, $true) }
                        else { $registry.CreateSubKey($location) }
        if (!$applications) { continue }

        try {
            if ($Disable) {
                $applications.DeleteSubKeyTree($appName, $false)
                continue
            }

            $entry = $applications.CreateSubKey($appName)
            try {
                $entry.SetValue('DESCRIPTION', "MoonCAD $version", 'String')
                $entry.SetValue('LOADER', $loader, 'String')
                $entry.SetValue('MANAGED', 1, 'DWord')
                $registered = $entry.CreateSubKey('Commands')
                try {
                    foreach ($command in $commands) { $registered.SetValue($command, $command, 'String') }
                }
                finally { $registered.Dispose() }
                # OnAutoCADStartup (2), OnCommandInvocation (4), and OnLoadRequest (8).
                $entry.SetValue('LOADCTRLS', 14, 'DWord')
            }
            finally { $entry.Dispose() }
        }
        finally { $applications.Dispose() }
    }
}
finally { $registry.Dispose() }

if ($Disable) { Write-Host 'MoonCAD autoload disabled. Start AutoCAD to apply.' }
else { Write-Host 'MoonCAD installed. Start AutoCAD 2025 and open a drawing.' }
