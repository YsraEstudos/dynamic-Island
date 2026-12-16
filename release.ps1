#requires -Version 7
<#
.SYNOPSIS
Publica uma nova versão: sobe o número, compila, gera o .zip, envia o código ao GitHub e cria a Release.

.DESCRIPTION
Um comando só. Os apps instalados veem a Release na próxima verificação (menu da ilha -> Check for updates) e se atualizam sozinhos.
Sem certificado, sem senha. Precisa de: dotnet, git e gh (GitHub CLI, já logado com `gh auth login`).
A árvore de trabalho precisa estar limpa (tudo commitado): o zip é compilado da pasta, então só assim ele corresponde
ao commit e à tag publicados. O commit da release leva apenas a mudança de versão em Directory.Build.props.

.PARAMETER Version
Número da nova versão (ex.: 0.5.0). Sem ele, sobe o último número (0.4.2 -> 0.4.3).

.EXAMPLE
.\release.ps1
.\release.ps1 -Version 1.0.0
#>
[CmdletBinding()]
param([string]$Version)

$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot

$props = Join-Path $PSScriptRoot 'Directory.Build.props'
$text = Get-Content -LiteralPath $props -Raw
if ($text -notmatch '<Version>(\d+)\.(\d+)\.(\d+)</Version>') { throw 'Não achei <Version> em Directory.Build.props.' }

if (-not $Version) { $Version = "$($Matches[1]).$($Matches[2]).$([int]$Matches[3] + 1)" }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Versão inválida '$Version'. Use o formato 1.2.3." }
$tag = "v$Version"

if (git tag --list $tag) { throw "A tag $tag já existe." }

$dirty = git status --porcelain
if ($LASTEXITCODE -ne 0) { throw 'git status falhou.' }
if ($dirty) {
    throw "Há alterações não commitadas. Faça commit (ou descarte) antes de publicar, para que o zip corresponda ao commit da release:`n$($dirty -join "`n")"
}

# Gate de testes: as três suítes (Core, Windows, SysGuard) precisam passar antes de qualquer mudança. Não há
# opção de pular. O testhost do sandbox pode não conseguir gravar em %TEMP%; por isso os testes usam uma pasta
# dentro de release-out/ (ignorada pelo git), que é apagada junto com o resto da saída da release.
# WindowsClipboardServiceTests.ExcludedFormat_IsIgnored_WhileNormalCopyIsCaptured depende do clipboard real e é
# instável: roda à parte, com até três tentativas.
$flaky = 'FullyQualifiedName~WindowsClipboardServiceTests.ExcludedFormat_IsIgnored_WhileNormalCopyIsCaptured'
$originalTemp = $env:TEMP
$originalTmp = $env:TMP
$testTemp = Join-Path $PSScriptRoot 'release-out\test-temp'
New-Item -ItemType Directory -Force -Path $testTemp | Out-Null
$env:TEMP = $testTemp
$env:TMP = $testTemp
try {
    Write-Host 'Rodando os testes...'
    dotnet test DynamicIsland.slnx --filter ($flaky.Replace('~', '!~'))
    if ($LASTEXITCODE -ne 0) { throw 'Os testes falharam. Nada foi publicado.' }
    $flakyPassed = $false
    foreach ($attempt in 1..3) {
        dotnet test tests/Island.Windows.Tests/Island.Windows.Tests.csproj --no-build --filter $flaky
        if ($LASTEXITCODE -eq 0) { $flakyPassed = $true; break }
        Write-Warning "Teste instável de clipboard falhou (tentativa $attempt de 3)."
    }
    if (-not $flakyPassed) { throw 'O teste de clipboard falhou nas três tentativas. Nada foi publicado.' }
} finally {
    $env:TEMP = $originalTemp
    $env:TMP = $originalTmp
}

$originalProps = $text
$text = $text -replace '<Version>[^<]+</Version>', "<Version>$Version</Version>"
Set-Content -LiteralPath $props -Value $text -NoNewline

# Qualquer falha até o commit devolve Directory.Build.props à versão anterior: nada foi publicado.
try {
    $out = Join-Path $PSScriptRoot 'release-out'
    $publish = Join-Path $out 'publish'
    $zip = Join-Path $out "DynamicIsland-$Version-win-x64.zip"
    Remove-Item -LiteralPath $out -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $out | Out-Null

    Write-Host "Compilando $tag..."
    dotnet publish src/Island.App/Island.App.csproj -c Release -r win-x64 --self-contained false -o $publish
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish falhou.' }

    # Smoke test: abre o build publicado (serviços falsos, sem travar na instância aberta) e exige código de saída 0.
    # Pega "o app compila mas não abre" (ex.: serviço não registrado na injeção de dependência) ANTES de publicar.
    Write-Host 'Teste de abertura do build publicado...'
    # Via Process direto (sem shell): Start-Process pode ser cancelado pelo SmartScreen/UAC no exe recém-compilado.
    $smokeInfo = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $publish 'DynamicIsland.exe'), '--smoke-test')
    $smokeInfo.WorkingDirectory = $publish
    $smokeInfo.UseShellExecute = $false
    try {
        $smoke = [System.Diagnostics.Process]::Start($smokeInfo)
    } catch {
        throw "O build publicado não conseguiu ser aberto para o smoke test: $($_.Exception.Message) Nada foi publicado."
    }
    if (-not $smoke.WaitForExit(30000)) {
        $smoke.Kill()
        throw 'O build publicado não terminou o teste de abertura em 30 s. Nada foi publicado.'
    }
    if ($smoke.ExitCode -ne 0) {
        throw "O build publicado NÃO abre (código $($smoke.ExitCode)). Veja %LocalAppData%\DynamicIsland\logs\island-*.log. Nada foi publicado."
    }

    [System.IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
} catch {
    Set-Content -LiteralPath $props -Value $originalProps -NoNewline
    throw
}

git add -- Directory.Build.props
git commit -m "Release $tag"
if ($LASTEXITCODE -ne 0) { throw 'git commit falhou.' }
git tag $tag
git push origin HEAD
if ($LASTEXITCODE -ne 0) { throw 'git push falhou.' }
git push origin $tag
if ($LASTEXITCODE -ne 0) { throw 'git push da tag falhou.' }

gh release create $tag $zip --title $tag --generate-notes
if ($LASTEXITCODE -ne 0) { throw 'gh release create falhou.' }

Write-Host "Pronto: $tag publicada. Os apps instalados se atualizam pelo menu da ilha."
