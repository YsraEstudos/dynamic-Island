# Dynamic Island Guard (Tampermonkey)

Userscript sempre ativo, **sem depender do modo Angry**, que faz três coisas:

1. **Troca de conta no X** — se a conta *logada* for `@_israelita`, o script abre o menu da conta
   e **troca automaticamente para a outra conta adicionada** (a aba continua aberta, agora na
   outra conta). Se não houver outra conta adicionada no navegador, aí sim bloqueia a página.
   Quem vale é a conta logada, lida da barra lateral do X — visitar o perfil de outra conta
   logado como `@_israelita` também troca, e visitar `@_israelita` logado em outra conta não
   faz nada.
2. **Conteúdo adulto** — qualquer página com domínio adulto conhecido, ou link/título com termos
   pornográficos, fecha imediatamente (o link é trocado por `about:blank` antes de carregar).
3. **Heartbeat identificado para o Dynamic Island** — a cada 30 s o script avisa o app em
   `127.0.0.1:31737`, dizendo qual navegador/instância está pingando (ex.: `edge-…`). Se você
   excluir/desativar o script **naquela** instalação, o app percebe — **só quando o navegador
   dela estiver aberto numa página normal** — e deixa o computador mudo, com as cores invertidas,
   até *aquela* instalação voltar. Outra instalação pingando não segura a punição nem a desfaz.
   Quando o heartbeat da própria instância retorna, o som e as cores anteriores são restaurados.

O custo é mínimo: nenhuma varredura contínua fora do X (no X, uma checagem leve de 1 s), e o app só
acorda quando um ping chega. Sem ping por 3 minutos com uma página normal aberta = script sumiu.

A troca de conta foi validada no X real, nas duas variantes de página que ele serve: a que tem
`data-testid` (alvo `button[data-testid="UserCell"]` com `aria-label` "Mudar para @...") e a que
vem praticamente sem `data-testid` após recarregar (alvo `[role="menuitemradio"]` no menu).
Por isso o script usa seletores vários (testid, aria-label e texto) em vez de um só.

## Instalar (Edge, Chrome e Firefox — o mesmo arquivo)

1. Instale a extensão **Tampermonkey** no navegador: <https://www.tampermonkey.net>
2. Abra o menu do Tampermonkey → **Dashboard** → aba **Utilitários** → **Importar de arquivo**
   e selecione `dynamic-island-guard.user.js` desta pasta. (Também funciona: abrir o arquivo
   `.user.js` no navegador e confirmar a instalação, ou colar o conteúdo num script novo.)
3. Se o navegador perguntar sobre o script acessar `127.0.0.1`, permita — é o heartbeat local.
4. Repita em cada navegador/perfil que você usar (a extensão é por navegador e por perfil de
   Chrome/Edge). Para a troca funcionar, as duas contas precisam estar **adicionadas** no
   mesmo perfil/navegador (menu da conta → "Adicionar uma conta existente").

## Testar

- Logado no X como `@_israelita`: a aba troca sozinha para a outra conta, sem fechar.
  Se só existir essa conta adicionada, a página é bloqueada.
- Logado como outra conta: o X abre normal, sem troca.
- Abrir um site adulto qualquer: fecha imediatamente, sem precisar do modo Angry.
- Desativar este script num navegador (com ele aberto numa página normal): em ~3 min o PC fica
  mudo e com cores invertidas, mesmo se outro navegador continuar pingando. Reativar e recarregar
  uma página restaura tudo.

## Observações

- A punição do Dynamic Island só existe na versão nova do app com o watchdog (a detecção foi
  implementada junto com este script; é preciso publicar/instalar essa versão para ativar).
- A punição só arma **depois do primeiro heartbeat** daquela instalação: antes disso, nada acontece.
  Atualize o script para a v1.2 (com identificação) nos navegadores onde ele estiver instalado —
  script antigo (sem identificação) continua funcionando como uma única fonte legada.
- Fechar o navegador inteiro daquela instalação não pune: a punição exige uma página normal
  aberta **naquele** navegador.
- Páginas onde userscript não roda (nova guia, `about:blank`, configurações do navegador) não
  contam para a punição — se você ficar mais de 3 min só nessas páginas, nada acontece; ao abrir
  uma página normal, o heartbeat volta e tudo se restaura.
- Se um dia a punição pegar e você quiser desfazer na mão: reinstale/reative o script e abra
  qualquer página — o som e as cores voltam sozinhos. Manualmente, dá para religar o som nas
  teclas de volume e desligar o filtro em Configurações → Acessibilidade → Filtros de cor.

## Arquivos

- `dynamic-island-guard.user.js` — o script.
- `guard.test.cjs` — testes da lógica pura (`node guard.test.cjs`).
