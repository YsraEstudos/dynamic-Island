#requires -Version 7
<#
.SYNOPSIS
Publica uma nova versão: sobe o número, compila, gera o .zip, envia o código ao GitHub e cria a Release.

.DESCRIPTION
Um comando só. Os apps instalados veem a Release na próxima verificação (menu da ilha -> Verificar atualizações) e se atualizam sozinhos.
Sem certificado, sem senha. Precisa de: dotnet, git e gh (GitHub CLI, já logado com `gh auth login`).
A árvore de trabalho precisa estar limpa (tudo commitado): o zip é compilado da pasta, então só assim ele corresponde
ao commit e à tag publicados. O commit da release leva apenas a mudança de versão em Directory.Build.props.

A execução é dividida em duas fases (preparar/empacotar e publicar) e é retomável: se falhar depois do commit ou do push
da tag, rodar o script de novo no mesmo commit retoma a mesma versão, sem subir o número e sem recriar a Release.
Só é retomada uma release cujo commit/tag exista e cuja Release ainda não esteja publicada no GitHub; depois de
publicada, rodar o script de novo (sem -Version) soma mais um número em Directory.Build.props.

.PARAMETER Version
Número da nova versão (ex.: 0.5.0). Sem ele, sobe o último número (0.4.2 -> 0.4.3), salvo quando retomando uma release.
Com -Version explícito, uma tag/commit existente sem Release é retomada; se a Release já estiver publicada, nada é feito.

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
$currentVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3])"

function Get-HeadSubject {
    $subject = git log -1 --format=%s
    if ($LASTEXITCODE -ne 0) { throw 'git log falhou.' }
    return $subject.Trim()
}

function Test-ReleasePublished([string]$name) {
    gh release view $name --json tagName 2>$null | Out-Null
    return $LASTEXITCODE -eq 0
}

# Heurística de retomada: uma execução anterior que criou o commit "Release vX" no HEAD (e talvez a tag/push) mas
# ainda não publicou a Release no GitHub é retomada em vX. Se vX já tem Release publicada, isso é uma release
# concluída: o caso normal soma mais um em Directory.Build.props (a versão atual) e publica a próxima. Com -Version
# explícito, commit/tag existente sem Release retoma; Release já publicada é no-op; tag de outro commit é erro.
$nextParts = $currentVersion -split '\.'
$nextVersion = "$($nextParts[0]).$($nextParts[1]).$([int]$nextParts[2] + 1)"
$headSubject = Get-HeadSubject
$resuming = $false
if ($Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Versão inválida '$Version'. Use o formato 1.2.3." }
    $tag = "v$Version"
    $localTagExists = [bool](git tag --list $tag)
    $remoteTagExists = $false
    $remoteTagHash = ''
    if (-not $localTagExists) {
        $remoteLines = @(git ls-remote --tags origin "refs/tags/$tag")
        if ($LASTEXITCODE -ne 0) { throw 'git ls-remote falhou.' }
        if ($remoteLines.Count -gt 0 -and $remoteLines[0]) {
            $remoteTagExists = $true
            $remoteTagHash = ($remoteLines[0] -split "`t", 2)[0]
        }
    }
    $artifactExists = ($headSubject -eq "Release $tag") -or $localTagExists -or $remoteTagExists
    if ($artifactExists) {
        if (Test-ReleasePublished $tag) {
            Write-Host "A Release $tag já está publicada. Nada a fazer."
            return
        }
        if ($headSubject -eq "Release $tag") {
            $resuming = $true
        }
        elseif ($localTagExists) {
            $tagHash = (git rev-list -n 1 $tag | Select-Object -First 1).Trim()
            $headHashNow = (git rev-parse HEAD | Select-Object -First 1).Trim()
            if ($tagHash -eq $headHashNow) { $resuming = $true }
            else { throw "A tag $tag já existe para outro commit (HEAD atual: '$headSubject'). Nada foi enviado." }
        }
        elseif ($remoteTagExists) {
            $headHashNow = (git rev-parse HEAD | Select-Object -First 1).Trim()
            if ($remoteTagHash -eq $headHashNow) { $resuming = $true }
            else { throw "A tag $tag já existe no remoto para outro commit (HEAD atual: '$headSubject'). Nada foi enviado." }
        }
    }
}
elseif ($headSubject -match '^Release v(\d+\.\d+\.\d+)$') {
    if (-not (Test-ReleasePublished "v$($Matches[1])")) {
        # Usa a versão do próprio commit, não a do arquivo, para retomar exatamente a tag criada.
        $Version = $Matches[1]
        $resuming = $true
    } else {
        $Version = $nextVersion
    }
}
else {
    $Version = $nextVersion
}
$tag = "v$Version"

if (-not $resuming) {
    if (git tag --list $tag) { throw "A tag $tag já existe." }
    $remoteTag = git ls-remote --tags origin "refs/tags/$tag"
    if ($LASTEXITCODE -ne 0) { throw 'git ls-remote falhou.' }
    if ($remoteTag) { throw "A tag $tag já existe no remoto." }
}

$dirty = git status --porcelain
if ($LASTEXITCODE -ne 0) { throw 'git status falhou.' }
if ($dirty) {
    throw "Há alterações não commitadas. Faça commit (ou descarte) antes de publicar, para que o zip corresponda ao commit da release:`n$($dirty -join "`n")"
}

# Gate de testes: as quatro suítes (Core, App, Windows, SysGuard) precisam passar antes de qualquer mudança. Não há
# opção de pular. O testhost do sandbox pode não conseguir gravar em %TEMP%; por isso os testes usam uma pasta
# dentro de release-out/ (ignorada pelo git), que é apagada junto com o resto da saída da release.
# WindowsClipboardServiceTests.ExcludedFormat_IsIgnored_WhileNormalCopyIsCaptured depende do clipboard real e é
# instável: roda à parte, com até três tentativas.
function Invoke-TestGate {
    $flaky = 'FullyQualifiedName~WindowsClipboardServiceTests.ExcludedFormat_IsIgnored_WhileNormalCopyIsCaptured'
    $originalTemp = $env:TEMP
    $originalTmp = $env:TMP
    $testTemp = Join-Path $PSScriptRoot 'release-out\test-temp'
    New-Item -ItemType Directory -Force -Path $testTemp | Out-Null
    $env:TEMP = $testTemp
    $env:TMP = $testTemp
    try {
        Write-Host 'Rodando os testes...'
        # Uma suíte por vez: os testes de input/clipboard/timing compartilham o SO e ficam instáveis quando as
        # quatro suítes rodam em paralelo sob carga (SettingsTamperWatch/Input já falharam assim).
        $projects = @(
            'tests/Island.Core.Tests/Island.Core.Tests.csproj',
            'tests/Island.App.Tests/Island.App.Tests.csproj',
            'tests/Island.Windows.Tests/Island.Windows.Tests.csproj',
            'tools/SysGuard.Tests/SysGuard.Tests.csproj'
        )
        foreach ($project in $projects) {
            dotnet test $project --filter ($flaky.Replace('~', '!~'))
            if ($LASTEXITCODE -ne 0) { throw "Os testes de $project falharam. Nada foi publicado." }
        }
        $flakyPassed = $false
        foreach ($attempt in 1..3) {
            dotnet test tests/Island.Windows.Tests/Island.Windows.Tests.csproj --no-build --filter $flaky
            if ($LASTEXITCODE -eq 0) { $flakyPassed = $true; break }
            Write-Warning "Teste instável de clipboard falhou (tentativa $attempt de 3)."
        }
        if (-not $flakyPassed) { throw 'O teste de clipboard falhou nas três tentativas. Nada foi publicado.' }
    }
    finally {
        $env:TEMP = $originalTemp
        $env:TMP = $originalTmp
        # Shut down VBCSCompiler/MSBuild servers so they release analyzer DLLs under release-out\test-temp.
        dotnet build-server shutdown | Out-Null
    }
}

function Build-ReleaseArtifact {
    $out = Join-Path $PSScriptRoot 'release-out'
    $publish = Join-Path $out 'publish'
    $zipPath = Join-Path $out "DynamicIsland-$Version-win-x64.zip"
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $out | Out-Null

    Write-Host "Compilando $tag..."
    dotnet publish src/Island.App/Island.App.csproj -c Release -r win-x64 --self-contained false -o $publish | Out-Host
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

    [System.IO.Compression.ZipFile]::CreateFromDirectory($publish, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    return $zipPath
}

# ---- Fase 1: preparar e empacotar (nada é enviado ao GitHub ainda) ----
$originalProps = $text
$zip = Join-Path $PSScriptRoot "release-out\DynamicIsland-$Version-win-x64.zip"
if ($resuming) {
    Write-Host "Retomando a publicação de $tag (commit atual: $headSubject)..."
    if (Test-Path -LiteralPath $zip) {
        Write-Host "Pulando testes e build: commit/tag já existem e o zip de release-out será reaproveitado."
    }
    else {
        # O commit já passou pelo gate de testes; sem o zip anterior, só recompila a partir do commit atual.
        try {
            $zip = Build-ReleaseArtifact
        }
        catch {
            Set-Content -LiteralPath $props -Value $originalProps -NoNewline
            throw
        }
    }
}
else {
    Invoke-TestGate

    $text = $text -replace '<Version>[^<]+</Version>', "<Version>$Version</Version>"
    Set-Content -LiteralPath $props -Value $text -NoNewline

    try {
        $zip = Build-ReleaseArtifact
    }
    catch {
        Set-Content -LiteralPath $props -Value $originalProps -NoNewline
        throw
    }
}

# ---- Fase 2: publicar (retomável; cada passo verifica o estado remoto antes de repetir) ----
if (-not $resuming) {
    git add -- Directory.Build.props
    git commit -m "Release $tag"
    if ($LASTEXITCODE -ne 0) {
        Set-Content -LiteralPath $props -Value $originalProps -NoNewline
        throw 'git commit falhou.'
    }
}

if (-not (git tag --list $tag)) {
    git tag $tag
    if ($LASTEXITCODE -ne 0) { throw 'git tag falhou.' }
}
$tagCommit = (git rev-list -n 1 $tag).Trim()
$headCommit = (git rev-parse HEAD).Trim()
if ($tagCommit -ne $headCommit) { throw "A tag $tag aponta para $tagCommit, mas HEAD é $headCommit. Nada foi enviado; resolva a tag antes de retomar." }

$branch = (git rev-parse --abbrev-ref HEAD | Select-Object -First 1).Trim()
if ($LASTEXITCODE -ne 0) { throw 'git rev-parse falhou.' }
if ($branch -eq 'HEAD') { throw 'O repositório está em HEAD destacado; faça checkout de uma branch antes de publicar.' }
$remoteBranch = @(git ls-remote origin "refs/heads/$branch")
if ($LASTEXITCODE -ne 0) { throw 'git ls-remote falhou.' }
$remoteHeadCommit = if ($remoteBranch.Count -gt 0 -and $remoteBranch[0]) { ($remoteBranch[0] -split "`t", 2)[0] } else { '' }
if ($remoteHeadCommit -ne $headCommit) {
    git push origin HEAD
    if ($LASTEXITCODE -ne 0) {
        throw "git push de $branch falhou. O commit local e o zip em release-out\DynamicIsland-$Version-win-x64.zip estão prontos; rode .\release.ps1 novamente para retomar $tag sem subir a versão."
    }
}
else {
    Write-Host "A branch $branch já está sincronizada com o remoto."
}

$remoteTag = git ls-remote --tags origin "refs/tags/$tag"
if ($LASTEXITCODE -ne 0) { throw 'git ls-remote falhou.' }
if (-not $remoteTag) {
    git push origin $tag
    if ($LASTEXITCODE -ne 0) {
        throw "git push da tag $tag falhou. O commit já está em main; rode .\release.ps1 novamente para retomar a tag/Release sem subir a versão."
    }
}

$releaseExists = $false
gh release view $tag --json tagName 2>$null | Out-Null
if ($LASTEXITCODE -eq 0) { $releaseExists = $true }
if (-not $releaseExists) {
    gh release create $tag $zip --title $tag --generate-notes
    if ($LASTEXITCODE -ne 0) {
        throw "gh release create falhou. O commit e a tag $tag já estão no remoto; rode .\release.ps1 novamente para retomar apenas a Release."
    }
}

Write-Host "Pronto: $tag publicada. Os apps instalados se atualizam pelo menu da ilha."
