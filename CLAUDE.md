# Dynamic Island

App WPF (.NET 10) em `src/`, testes em `tests/`. Visão geral e auto-update: `README.md`.

## Publicar uma versão nova (auto-update)
O usuário não quer rodar nada no terminal. Quando ele pedir para publicar, lançar ou atualizar a versão do app, **rode você mesmo**, na raiz do projeto:

```
pwsh -NoProfile -File .\release.ps1            # sobe o último número (0.4.1 -> 0.4.2)
pwsh -NoProfile -File .\release.ps1 -Version 1.0.0   # só se ele pedir um número
```

O script roda `dotnet test DynamicIsland.slnx` (as quatro suítes) e aborta se falhar; o teste instável `WindowsClipboardServiceTests.ExcludedFormat_IsIgnored_WhileNormalCopyIsCaptured` roda à parte com até três tentativas. Não há opção de pular testes: o próprio script aponta `TEMP`/`TMP` dos testes para `release-out\test-temp` (onde o testhost do sandbox consegue gravar) e restaura o ambiente depois. Antes, **faça commit das alterações** com uma mensagem que descreva a mudança: o script aborta se a árvore de trabalho não estiver limpa, para que o zip corresponda ao commit publicado. O script sobe `<Version>` em `Directory.Build.props`, compila, gera o zip, faz o commit "Release vX" (só com a versão) + tag + push e cria a Release no GitHub. Não pede senha nem certificado. Depois confira com `gh release list --repo YsraEstudos/dynamic-Island` e diga ao usuário que ele atualiza pelo menu da ilha (botão direito → Instalar atualização).

O `release.ps1` abre o build publicado com `--smoke-test` e aborta se o app não abrir (v0.4.12 saiu quebrada por um serviço não registrado em `ServiceRegistration`). Se o script abortar por isso, corrija o app, não pule o teste. Veja "Armadilhas do auto-update" no `README.md`.

Não use MSIX nem assinatura: foi removido de propósito. O app instalado do usuário fica em `%LocalAppData%\Programs\DynamicIsland`.

## Atenção
- Ao editar arquivos, preserve o fim de linha existente (vários arquivos são CRLF).
- Não coloque segredos no repositório (ele é público): chaves FCM, `.pfx`, tokens.
