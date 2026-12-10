#requires -Version 7.4
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$helper=Join-Path $PSScriptRoot 'packaging/Agenda.ps1'
if(Test-Path -LiteralPath $helper) { . $helper }
function Check([bool]$Value,[string]$Message) { if(!$Value) { throw $Message } }
function Rejected([scriptblock]$Action,[string]$Pattern) {
    $errorRecord=$null
    try { & $Action | Out-Null } catch { $errorRecord=$_ }
    Check ($null -ne $errorRecord -and $errorRecord.ToString() -match $Pattern) "Expected rejection matching $Pattern; got $errorRecord"
}
Check ([bool](Get-Command New-AgendaInstaller -ErrorAction SilentlyContinue)) 'Missing shared installer adapter.'
$fixture=Join-Path ([IO.Path]::GetTempPath()) ('AgendaInstallers-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path "$fixture/consumer/scripts/packaging" -Force
try {
    # A missing checkout must fail before application restore/publish starts.
    Rejected { Get-AgendaBuildToolsRoot "$fixture/consumer" } 'git submodule update --init --recursive'
    Copy-Item -LiteralPath "$root/scripts/package.ps1" -Destination "$fixture/consumer/scripts/package.ps1"
    Copy-Item -LiteralPath $helper -Destination "$fixture/consumer/scripts/packaging/Agenda.ps1"
    Rejected { & "$fixture/consumer/scripts/package.ps1" } 'git submodule update --init --recursive'

    $tools=Get-AgendaBuildToolsRoot $root
    Check ((Get-Content "$tools/VERSION" -Raw).Trim() -eq '0.5.0') 'Build tools version stays separate from Agenda version.'
    $commit=(& git -C $tools rev-parse HEAD).Trim()
    Check ($commit -eq 'bdcc64f1afc515a4676f75da1a6a8eb473b032a5') 'Exact v0.5.0 tool checkout.'
    Check (!(Test-Path "$root/tools/msi") -and !(Test-Path "$root/scripts/packaging/Msix.ps1")) 'Duplicate installer implementations removed.'

    # Golden identities from the released v1 installer, independent of v2 tooling.
    $null=New-Item -ItemType Directory -Path "$fixture/identity payload" -Force
    Set-Content "$fixture/identity payload/Agenda.App.exe" 'synthetic identity input'
    $identities=@{
        x64=@('{9DD45745-B8B1-8A4B-BBAD-45FF57BD5125}','{27323106-C14F-8263-BF0A-E586604CD18E}','{CCF474A2-7EF5-8DF1-B0E1-20667E718D4E}')
        ARM64=@('{96A905D2-C856-885F-8322-8B339316CEB5}','{34BE5636-3C0C-85A7-AAB4-D2626E449000}','{C7319C79-F0E7-8605-8265-DE766E0F962B}')
    }
    foreach($arch in @('x64','ARM64','X64','arm64')) {
        $path="$fixture/resolved-$arch-$([guid]::NewGuid().ToString('N')).json"
        New-AgendaMsiConfiguration -Root $root -PayloadDirectory "$fixture/identity payload" -Version 0.5.0 -Architecture $arch -Path $path
        $config=Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
        Check ($config.schemaVersion -eq 2 -and $config.architecture -eq $arch) 'Resolved v2 architecture.'
        Check ($config.architecture -cin @('x64','ARM64')) 'Case-insensitive public arguments resolve to the canonical schema architecture.'
        Check ($config.product.upgradeCode -ceq $identities[$arch][0] -and $config.product.productCode -ceq $identities[$arch][1] -and $config.components['Agenda.App.exe'] -ceq $identities[$arch][2]) 'V2 preserves released upgrade/product/component identities.'
        Check ($config.installation.directoryName -ceq "Agenda ($($arch.ToLowerInvariant()))" -and $config.installation.menuDirectoryName -ceq $config.installation.directoryName) 'V2 preserves architecture-specific installed folders.'
        Check ($config.installation.scope -eq 'choice' -and $config.installation.defaultScope -eq 'user' -and $config.installation.restartManager -eq 'disabled') 'Scope choice defaults to user; unsafe running-app shutdown remains disabled.'
        Check ($config.ui.logo -eq 'Assets/Agenda.ico' -and !$config.ui.allowDirectoryChange -and $config.ui.completion.launchApplication -and $config.ui.completion.launchApplicationChecked) 'Reference-consumer branded wizard and preselected Launch.'
        Rejected { New-AgendaMsiConfiguration -Root $root -PayloadDirectory "$fixture/identity payload" -Version 0.5.0 -Architecture $arch -Path $path } 'already exists'
    }

    # Stub only the external command boundary to inspect product translation;
    # real native engine tests and application packages cover the actual tools.
    $null=New-Item -ItemType Directory -Path "$fixture/consumer/external/winbuildtools/msi" -Force
    $null=New-Item -ItemType Directory -Path "$fixture/consumer/external/winbuildtools/msix" -Force
    $null=New-Item -ItemType Directory -Path "$fixture/consumer/external/winbuildtools/common" -Force
    $null=New-Item -ItemType Directory -Path "$fixture/consumer/external/winbuildtools/signing" -Force
    foreach($relative in @('common/Tools.ps1','common/Artifacts.ps1','signing/Signing.ps1','msi/Identity.ps1','msi/config-v2.schema.json')) { Set-Content "$fixture/consumer/external/winbuildtools/$relative" '# Fixture boundary only' }
    $null=New-Item -ItemType Directory -Path "$fixture/consumer/deployment" -Force
    $null=New-Item -ItemType Directory -Path "$fixture/payload" -Force
    Copy-Item -LiteralPath "$root/deployment/AppxManifest.xml" -Destination "$fixture/consumer/deployment/AppxManifest.xml"
    Copy-Item -LiteralPath "$root/deployment/msi.json" -Destination "$fixture/consumer/deployment/msi.json"
    Set-Content "$fixture/consumer/external/winbuildtools/VERSION" '0.5.0'
    Set-Content "$fixture/consumer/external/winbuildtools/verify.ps1" '# Fixture entry point'
    Set-Content "$fixture/consumer/external/winbuildtools/msi/package.ps1" @'
param($Config,$PayloadDirectory,$Version,$Architecture,$OutputDirectory)
[pscustomobject]@{Artifact="$OutputDirectory/Agenda-$Version-$Architecture.msi";Config=$Config;Payload=$PayloadDirectory;Version=$Version;Architecture=$Architecture}
'@
    Set-Content "$fixture/consumer/external/winbuildtools/msix/package.ps1" @'
param($PayloadDirectory,$Manifest,$OutputDirectory)
$null=New-Item -ItemType Directory -Path $OutputDirectory
$artifact=Join-Path $OutputDirectory 'package-unsigned.msix'
[IO.File]::WriteAllText($artifact,'synthetic external artifact')
[pscustomobject]@{Artifact=$artifact;Manifest=$Manifest;Payload=$PayloadDirectory}
'@
    $msi=New-AgendaInstaller -Root "$fixture/consumer" -Format Msi -PayloadDirectory "$fixture/payload" -Version 7.8.9 -Architecture ARM64 -OutputDirectory "$fixture/msi output"
    Check ($msi.Version -eq '7.8.9' -and $msi.Architecture -eq 'ARM64' -and [IO.Path]::GetFullPath($msi.Config) -eq [IO.Path]::GetFullPath("$fixture/msi output.configuration.json")) 'MSI receives caller product/version/architecture/resolved configuration.'
    $msix=New-AgendaInstaller -Root "$fixture/consumer" -Format Msix -PayloadDirectory "$fixture/payload" -Version 7.8.9 -Architecture ARM64 -Publisher 'CN=Selected.Publisher' -OutputDirectory "$fixture/msix output"
    [xml]$manifest=Get-Content -LiteralPath $msix.Manifest -Raw
    Check ($manifest.Package.Identity.Version -eq '7.8.9.0' -and $manifest.Package.Identity.ProcessorArchitecture -eq 'arm64' -and $manifest.Package.Identity.Publisher -eq 'CN=Selected.Publisher') 'Agenda translates MSIX manifest metadata for external packer.'
    Check (!(Test-Path "$fixture/payload/AppxManifest.xml")) 'Product manifest never mutates portable publish directory.'
    Check (Test-Path -LiteralPath $msix.Artifact) 'Return actual external artifact for later Agenda signing/hashes.'
    Write-Host 'Shared installer adapter checks passed.'
} finally {
    $target=[IO.Path]::GetFullPath($fixture)
    if([IO.Path]::GetDirectoryName($target) -ne [IO.Path]::GetTempPath().TrimEnd('\') -or [IO.Path]::GetFileName($target) -notlike 'AgendaInstallers-*') { throw 'Unsafe installer test cleanup.' }
    Remove-Item -LiteralPath $target -Recurse -Force
}
