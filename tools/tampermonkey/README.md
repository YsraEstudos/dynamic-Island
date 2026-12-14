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
   `127.0.0.1:31737`, dizendo qual navegador/instância está pingando (ex.: `edge-…`). Após três
   minutos sem sinal daquela instância, o app avisa se encontrar uma janela não minimizada
   do navegador que parece estar em uma página normal. O aviso registra a instância e a hora
   do último sinal recebido. A falta de sinal pode ocorrer com uma aba congelada, fechada,
   descartada ou com uma falha na chamada local. O aviso não muda o som nem as cores.

O app usa um listener local e agenda uma checagem no próximo vencimento. Cada instância gera
um aviso por interrupção. Quando a própria instância volta a enviar sinais, o monitoramento é rearmado.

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
- Quando todos os sinais de uma instância pararem e houver uma janela elegível do navegador,
  após aproximadamente três minutos aparece o aviso «Sinal do Tampermonkey interrompido».
  Outra instância pode continuar enviando sinais sem impedir esse aviso.

## Observações

- O monitoramento começa **depois do primeiro heartbeat** daquela instalação.
  Atualize o script para a v1.2 (com identificação) nos navegadores onde ele estiver instalado —
  scripts antigos (sem identificação) usam uma fonte legada até chegar o primeiro heartbeat
  identificado. A partir daí, só as instâncias identificadas são monitoradas.
- Janelas minimizadas, processos em segundo plano sem janela e páginas internas conhecidas
  adiam o aviso. O título da janela orienta a triagem. Ele não identifica o perfil, a aba
  responsável pelo último sinal ou o estado da extensão.
- Ao atualizar de uma versão que tenha deixado uma punição gravada, o Dynamic Island tenta
  restaurar os controles de som e cor afetados no próximo início.

## Arquivos

- `dynamic-island-guard.user.js` — o script.
- `guard.test.cjs` — testes da lógica pura (`node guard.test.cjs`).
