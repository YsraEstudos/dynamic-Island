# Gera o zip para enviar à loja (Edge Add-ons / Chrome Web Store): pwsh -File .\pack.ps1
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    node build-rules.cjs | Out-Null
    node guard.test.cjs | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Os testes da extensão falharam.' }
    $version = (Get-Content extension/manifest.json -Raw | ConvertFrom-Json).version
    New-Item -ItemType Directory -Force dist | Out-Null
    $zip = Join-Path (Resolve-Path dist) "dynamic-island-guard-$version.zip"
    if (Test-Path $zip) { Remove-Item $zip }
    # _metadata é gerado pelo navegador ao carregar a pasta sem empacotar; não vai para a loja.
    Compress-Archive -Path (Get-ChildItem extension -Exclude _metadata).FullName -DestinationPath $zip
    Write-Host "Pacote: $zip"
} finally { Pop-Location }
