# Dynamic Island Guard (extensão Edge/Chrome)

Substituiu o antigo userscript do Tampermonkey (removido). Faz:

1. **Troca de conta no X**: se a conta logada for `@_israelita`, troca para a outra conta adicionada;
   sem outra conta, bloqueia a página. Mesma lógica validada do userscript.
2. **Conteúdo adulto**: bloqueia na rede (antes de a página carregar) os domínios da lista e os hosts com
   rótulos como `porn`/`xxx`/`sex`; o content script ainda fecha páginas por link/título.

A diferença está na trava: o **SysGuard** (serviço SYSTEM) grava a política `ExtensionInstallForcelist`.
Com ela, o navegador instala a extensão sozinho e **não deixa desativar nem remover**, e o serviço
reaplica a política se alguém apagar a chave. O mesmo serviço também desliga a janela anônima/InPrivate,
o modo convidado e a criação de perfil novo (lugares onde a extensão não rodaria).
Código: `src/SysGuard/Core/GuardExtension.cs`.

Por que publicar na loja: em Windows fora de domínio, Edge e Chrome **só** instalam à força extensões
publicadas nas lojas oficiais. A publicação é **não listada** (ninguém acha pela busca).

## Vigia no Dynamic Island (antes da loja)

O app (`GuardExtensionWatchdogService`) lê a cada 10 s o `Secure Preferences`/`Preferences` dos perfis
obrigatórios (`RequiredProfiles`: hoje só o **Edge · Perfil 1**, pasta `Default`). Se neles a extensão estiver desativada ou ausente,
o som fica mudo e as cores invertidas; mexer no som ou no filtro é desfeito na checagem seguinte. Quando todos os
perfis voltam a ter a extensão ativa, som e cores voltam ao que eram (o estado fica salvo, vale após reiniciar).

O SysGuard (1.1.6+) também bloqueia `edge://extensions` no Edge (política `URLBlocklist`, reaplicada pelo
serviço): a extensão não pode ser desativada nem removida por ali. Desativar a proteção do SysGuard com a senha
libera a página até o próximo reinício.

Só conta a cópia carregada de `%LocalAppData%\DynamicIsland\guard-extension`: o app grava essa pasta a partir
dos arquivos embutidos e reescreve qualquer arquivo apagado ou editado. Carregue a extensão ("Carregar sem
compactação", com o modo de desenvolvedor ligado) **dessa pasta**. Depois de publicada, a versão
da loja também conta (IDs em `GuardExtensionFiles.StoreIds`).

## Gerar o pacote

```
pwsh -File .\pack.ps1      # roda os testes e gera dist\dynamic-island-guard-<versão>.zip
```

`node guard.test.cjs` roda só os testes. Mudou a lista de domínios no `guard.js`? Rode `node build-rules.cjs`.

## Publicar (uma vez por loja)

**Edge Add-ons** (grátis): <https://partner.microsoft.com/dashboard/microsoftedge/overview>
1. Crie a conta de desenvolvedor → **Criar nova extensão** → envie o zip.
2. Em **Disponibilidade**, escolha **Oculta** (hidden).
3. Em **Propriedades**, categoria "Produtividade"; política de privacidade: a extensão não coleta dados.
4. Envie para revisão (pode levar alguns dias úteis).
5. Copie o **CRX ID** (32 letras) da página da extensão.

**Chrome Web Store** (taxa única de US$ 5): <https://chrome.google.com/webstore/devconsole>
1. Cadastre-se → **Novo item** → envie o zip. O **ID do item** (32 letras) aparece logo após o envio.
2. **Visibilidade: Não listado**.
3. Aba **Práticas de privacidade**: finalidade única ("bloqueio pessoal de conta e de conteúdo adulto"),
   justificativa de `declarativeNetRequest` (bloquear sites adultos) e do acesso a todos os sites
   (o bloqueio precisa ver qualquer página), e certifique que não coleta dados.
4. Envie para revisão. O acesso a todos os sites costuma deixar a revisão mais longa.

## Ativar a trava

Com os dois IDs: preencher `EdgeId` e `ChromeId` em `GuardExtension.cs`, subir `ComponentVersion` em
`src/SysGuard/Core/AppInfo.cs` e publicar uma versão da ilha. Ao atualizar, a ilha reinstala o SysGuard
(um UAC) e o serviço grava as políticas. Feche e reabra os navegadores; confira em `edge://policy` e
`chrome://policy`, e em `edge://extensions` a extensão aparece com o aviso "instalada pela organização".


## Limites conhecidos

- Desativar a proteção pelo menu do SysGuard (com a senha) remove as políticas até o próximo reinício:
  é a válvula de escape prevista.
- Firefox ainda não está coberto (exige assinatura na AMO e `policies.json`).
- Quem é administrador da máquina sempre pode desfazer; a trava é atrito, não cofre.
