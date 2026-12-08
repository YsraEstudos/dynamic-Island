# Plano de desempenho do Guardion Connect

**Data da auditoria** 02/12/2026  
**Escopo** Guardion Connect no Windows, incluindo a interface, descoberta de pares, clipboard, arquivos, pastas e controle remoto. O serviço de bloqueio do SysGuard tem uma trilha própria ao final.

Comece por reduzir o trabalho que ocorre com a janela parada e por limitar o acúmulo de eventos quando a rede ou o notebook atrasam. A medição curta do YSR-PC mostrou baixo uso médio de CPU, uma gravação de log por atualização periódica de presença e cerca de 32 MiB de memória privada. As maiores oportunidades de reduzir picos estão no clipboard de imagem, nas filas do controle remoto e nas alocações durante transferências. Trate cada uma com uma comparação antes e depois na mesma carga.

## Medição inicial

Amostra passiva do processo `C:\GuardionConnect\SysGuard.exe` no YSR-PC, Ryzen 5 4600G com 12 processadores lógicos, Windows 11 Home. A janela de dispositivos estava aberta. Descoberta broadcast, clipboard, recebimento de arquivos e aceite de controle estavam habilitados. O log desse intervalo não registrou transferências ou início de captura. A amostra durou 40,26 s e teve 41 leituras entre 15h12min06s e 15h12min46s.

| Métrica | Valor observado |
| --- | --- |
| Tempo de CPU do processo | 0,1406 s |
| CPU média | 0,029% da capacidade total da máquina e 0,349% de um núcleo lógico |
| Maior amostra de CPU de aproximadamente 1 s | 3,11% de um núcleo lógico |
| Memória privada comprometida | 31,81–32,26 MiB |
| Memória residente no processo, incluindo páginas compartilháveis | 129,17–130,68 MiB |
| Threads e handles do processo | 27–28 threads e 1.094–1.108 handles |
| Contadores de escrita do processo | 13 operações e 1.742 bytes no intervalo |
| Presença registrada no log | 13 mensagens de atualização de par |
| Conexões observadas ao final | Uma escuta TCP, três conexões estabelecidas e um endpoint UDP de descoberta |

A memória residente e a privada medem coisas diferentes. O heap gerenciado é uma terceira medida. Use memória privada, heap, crescimento de handles e estabilidade após repouso para avaliar retenção. Use a memória residente para entender pressão física e compartilhe sua mediana e seu pico no relatório. A amostra atual é um ponto de partida para repouso aparente. Latência, consumo sob carga e impacto em bateria ainda precisam de medições próprias. Use ETW para atribuir as operações de escrita do processo e medir separadamente o I/O físico de disco. [Contadores do runtime .NET](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/available-counters) · [Perfis de recursos do WPR](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/recording-for-resource-based-analysis)

O executável instalado e o Release em `GuardionConnect-teste` tinham a mesma DLL, SHA-256 `796D2E3BC972F8710B1399A2CACD597E16C5261DCABF2F1CF71B7E87D1C4B5A8`. Esse é o binário de comparação. O serviço `SysGuardSvc` retornou 1060, que indica que estava ausente no YSR-PC. Por isso, nenhum dos números acima deve ser atribuído ao bloqueador nem ao app Dynamic Island.

## Ordem de execução

| Etapa | Prioridade | Entrega |
| --- | --- | --- |
| 0 | P0 | Instrumentação e matrizes de comparação nos dois PCs |
| 1 | P1 | Menos gravações, despertar de threads e trabalho de interface em repouso |
| 2 | P1 | Controle remoto com filas limitadas, retorno rápido e recuperação mensurável |
| 3 | P1 | Clipboard com uso de memória limitado e aplicação fora do leitor de rede |
| 4 | P2 | Transferência de arquivos e ZIP com menos alocação, I/O e trabalho de interface |
| 5 | P2 | Menos conexões redundantes e melhor uso do modo em segundo plano |
| 6 | P3 | Avaliações condicionadas pelo perfil, incluindo distribuição e serviço do bloqueador |

As etapas 2 e 3 tratam picos e travamentos. Quando o tempo for curto, entregue primeiro a correção de baixo risco nos logs da etapa 1 e os limites de fila da etapa 2. Mantenha cada alteração isolada para identificar ganhos e regressões.

## Etapa 0 — estabelecer a referência

1. Registre o SHA-256 da DLL, versão do Windows e do .NET, configurações do Guardion, meio de rede, estado de energia, estado da janela e papéis de remetente e destinatário. No notebook, anote se está na bateria ou na tomada. Use o mesmo estado do antivírus entre as rodadas para preservar a comparação.
2. Faça aquecimento de 60 s e três amostras de 5 min por cenário em repouso. Alterne Release de referência e Release candidato. Registre CPU na forma de segundos por minuto, memória privada, memória residente, heap gerenciado, taxa de alocação, pausas do GC, threads, handles, operações de arquivo, tráfego de rede e despertares. Para arquivos, meça também CPU por GiB e tempo até começar a transferência. Para clipboard e controle, meça latência p50 e p95.
3. Colete os contadores do runtime em CSV com `dotnet-counters`. Use WPR/WPA quando precisar atribuir CPU, I/O, registro, rede ou despertares a uma rotina. Rode os perfis pesados em passadas separadas, pois a própria coleta pode afetar o teste. Já há `wpr.exe` no YSR-PC. [dotnet-counters](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-counters) · [Perfis internos do WPR](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/built-in-recording-profiles)
4. Acrescente métricas locais de fila de input, idade do movimento mais antigo, reconexões, tempo de ACK, supressão de eventos, tamanho do cache de imagem, atualizações de interface e bytes enviados. Conte eventos em memória e publique agregados em intervalos. Conteúdo do clipboard, teclas, arquivos pessoais e identificadores completos ficam fora dessa telemetria.
5. Use cargas sintéticas repetíveis conforme a matriz. Capture a linha de base dos primeiros cenários antes de escolher limites definitivos.

| Cenário | Como comparar |
| --- | --- |
| Repouso | Aberto e minimizado, com e sem par visível, com um e com dois lados iniciando o link. Repetir com descoberta desligada, broadcast e DNS-SD. |
| Controle | Dois monitores no YSR-PC, borda esquerda, ida e volta repetidas, jogo em tela cheia, Wi-Fi com perda e fechamento do notebook durante a captura. Usar o periférico real e simular taxas de 125, 500 e 1.000 eventos de movimento por segundo em teste de carga local. |
| Clipboard | Texto, HTML, RTF e PNG pequeno e grande, em ambos os sentidos e com rajadas. Repetir com destinatário ocupado, sem par autorizado e com mais de um destinatário. |
| Arquivos | 20 MiB, 512 MiB e 1 GiB. Rodar 5 GiB quando houver espaço. Incluir pausas, retomada, cancelamento, destino cheio e arquivos que mudam enquanto são preparados. |
| Pastas | Muitos arquivos pequenos, um conjunto de fotos, subpastas vazias e arquivos incompressíveis. Medir espaço temporário e latência de cancelamento. |
| Carga combinada | Transferir arquivo e sincronizar clipboard enquanto alterna o controle. Medir responsividade, possível saturação de rede e recuperação do mouse após a queda. |
| Longa duração | Repouso de 8 h e 100 ciclos de abrir/fechar, conectar/desconectar e armar/parar input. Exercitar troca de Wi-Fi e suspensão/retomada. |

## Etapa 1 — diminuir consumo em repouso

1. **Descoberta e log.** Atualização de presença incrementa a revisão e grava uma linha mesmo quando nome, endereço, porta e capacidades continuam idênticos. Atualize a validade de presença em memória. Registre entrada, expiração, mudança de dados e erro, com contadores agregados para os anúncios. Teste que o par ainda sai da lista ao expirar e que a mudança de IP aparece imediatamente. Compare especialmente as operações de escrita por minuto.
2. **Esperas de rede.** Broadcast e mDNS usam thread de recepção com timeout de 250 ms e agendamento que volta a cada 100 ms. Troque por recepção assíncrona cancelável e espera até o próximo anúncio ou mudança de rede. Mantenha o intervalo e o TTL atuais na primeira rodada. Depois avalie cadências em segundo plano somente se a latência de descoberta e a expiração com perda de pacotes continuarem aceitáveis.
3. **Atualização da janela.** Separe a revisão de dados visíveis da atualização de presença. Aplique diffs por par. Atualize a contagem regressiva de pareamento somente quando ela estiver aberta e deixe a janela minimizada sem reconstruções periódicas. Na lista da rede, atualmente cada verificação por endereço chama `PeerStore.All()`. Carregue um índice de endereços normalizados uma vez por mudança e reaproveite. Mantenha seleção, status e expiração precisos.
4. **Preferências e pausa em tela cheia.** Leia as preferências de alto uso de um snapshot atualizado ao salvar as opções. O armazenamento atual abre a chave HKCU em cada leitura. Mantenha notificações ou uma estratégia explícita de atualização entre processos antes de habilitar cache de opções de privacidade. Inicie o monitor de tela cheia quando houver função relevante habilitada. Se o perfil apontar CPU nesse monitor, teste reação a mudanças de janela e tamanho com verificação de segurança para jogos que entram em tela cheia sem trocar o foco. Repare o ciclo de criação, cancelamento e descarte do token do monitor ao testar reinícios; hoje `Stop()` limpa a referência antes de `Dispose()` poder descartá-la. [Eventos de janela do Windows](https://learn.microsoft.com/en-us/windows/win32/winauto/event-constants) · [SetWinEventHook](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwineventhook)
5. **Escrita de diagnóstico.** Primeiro remova eventos repetitivos e meça novamente. Se remanescer custo relevante, agrupe gravações diagnósticas em lotes com limite de fila, rotação e descarte definidos. Preserve erros, início e fim de conexão, revogação e encerramento de captura em nível informativo. O caminho de cancelamento precisa continuar independente do disco.

**Pontos de trabalho** [DiscoveryOptions.cs](../tools/SysGuard/Connect/Discovery/DiscoveryOptions.cs#L27) · [DiscoveryService.cs](../tools/SysGuard/Connect/Discovery/DiscoveryService.cs#L340) · [MdnsDiscovery.cs](../tools/SysGuard/Connect/Discovery/Mdns/MdnsDiscovery.cs#L409) · [DevicesForm.cs](../tools/SysGuard/Connect/Ui/DevicesForm.cs#L416) · [GamePauseMonitor.cs](../tools/SysGuard/Connect/Desktop/GamePauseMonitor.cs#L68) · [ConnectSettingsStore.cs](../tools/SysGuard/Connect/Core/ConnectSettingsStore.cs#L66) · [ConnectLog.cs](../tools/SysGuard/Connect/Core/ConnectLog.cs#L66)

## Etapa 2 — evitar atraso e crescimento de fila no controle

1. **Limite o atraso dos movimentos.** O lote de até 64 pontos reduz parte das mensagens, mas a fila de saída permite crescimento sem limite. Coalesça posições consecutivas antes da serialização e defina orçamento por idade e por quantidade. Controle a frequência na faixa que der melhor resposta no teste com o mouse real. Preserve a posição que antecede um clique, a ordem de botões e teclas e o estado das teclas pressionadas. Em saturação da fila de comandos, devolva o controle local e libere o que foi injetado.
2. **Evite que a saúde e a saída fiquem atrás de movimentos.** Faça ACK, `PING/PONG` e liberação progredirem sob backlog. O leitor do canal deve continuar único, e uma leitura cancelada que deixou o fluxo incerto exige novo canal. Descarte movimentos de captura anterior depois de voltar ou reconectar. Mantenha a regra de suprimir input só após confirmação de que o destino conseguiu mover o cursor.
3. **Otimize depois de limitar.** Meça alocação por lote e o custo de uma chamada Win32 por ponto. Considere buffers reutilizáveis ou injeção em lote no destino somente se os dados apontarem esse custo. Avalie `SendInput` e latência visual em ambos os PCs, inclusive com dois monitores e DPI diferente.
4. **Prove a recuperação.** Compare 100 idas e voltas na mesma borda, duplo cruzamento rápido, falha de ACK, perda de rede, jogo em tela cheia e retorno por Ctrl+Alt+Esc, Ctrl+Alt+Pause e borda. A versão candidata deve recuperar o mouse local ao falhar e só recomeçar a captura em uma nova tentativa. Confirme que `RELEASE_ALL` solta teclas e botões nas saídas e que o notebook recebe uma segunda captura depois de voltar ao YSR-PC.

**Pontos de trabalho** [InputCoordinator.cs](../tools/SysGuard/Connect/Input/InputCoordinator.cs#L59) · [InputCoordinator.cs](../tools/SysGuard/Connect/Input/InputCoordinator.cs#L369) · [InputSender.cs](../tools/SysGuard/Connect/Input/InputSender.cs#L28) · [InputReceiver.cs](../tools/SysGuard/Connect/Input/InputReceiver.cs#L104) · [Win32InputSink.cs](../tools/SysGuard/Connect/Input/Win32/Win32InputSink.cs#L47)

## Etapa 3 — reduzir picos no clipboard

1. **Capture sob demanda.** Antes de decodificar, confira se a política permite sincronização e se há sessão autorizada. Simplifique o callback para notificar uma fila limitada. Use sequência do clipboard para cancelar trabalhos vencidos e mantenha até um item pendente quando a carga justificar. Valide tamanho guardando o filtro de privacidade e o bloqueio de eco. Limite a leitura de texto antes de `PtrToStringUni` formar uma string inteira. Inspecione tamanho e dimensões de imagem antes de reter cópias desnecessárias.
2. **Limite byte a byte e expire de verdade.** Quatro entradas de 32 MiB permitem até 128 MiB de PNG retido no cache, limite teórico que não apareceu na amostra. O vencimento padrão é 60 s, porém a remoção acontece quando há nova oferta ou tentativa de consumo. Aplique um teto total em bytes, elimine itens vencidos sem depender da próxima cópia e limpe ao desligar, revogar ou fechar. Teste concorrência e múltiplos destinatários, pois a operação atual retira a entrada inteira no primeiro `CLIP_GET`.
3. **Reduza cópias e revalide a autorização.** A recepção grande aloca `MemoryStream(offer.Bytes)` e depois cria outro array com `ToArray()`. Calcule SHA-256 incremental durante a leitura e entregue um buffer de propriedade explícita ou stream limitado. Reutilize o hash já calculado pelo emissor na oferta. Confira política, autorização e sequência novamente antes de escrever no clipboard.
4. **Tire o Windows clipboard do caminho do leitor de rede.** Uma gravação de texto, HTML ou imagem cria thread STA e espera até 5 s. Reuse um trabalhador STA com fila limitada para esses pedidos. Descarregue codificação PNG e transferência grande em trabalho controlado mantendo o leitor do link livre. Teste indisponibilidade do clipboard e cópias seguidas sem perder o item mais recente nem atrasar o retorno do mouse.

**Pontos de trabalho** [WindowsClipboardWatcher.cs](../tools/SysGuard/Connect/Clipboard/WindowsClipboardWatcher.cs#L216) · [ClipboardBridge.cs](../tools/SysGuard/Connect/Clipboard/ClipboardBridge.cs#L103) · [ClipboardWriter.cs](../tools/SysGuard/Connect/Clipboard/ClipboardWriter.cs#L41) · [ClipboardImageCache.cs](../tools/SysGuard/Connect/Clipboard/ClipboardImageCache.cs#L10) · [ConnectAgent.cs](../tools/SysGuard/Connect/Agent/ConnectAgent.cs#L750)

## Etapa 4 — reduzir custo de arquivos e pastas

1. **Controle o progresso.** O envio reporta progresso por bloco de 16 KiB. Em rede rápida isso pode gerar milhares de notificações por segundo. Atualize a interface por tempo ou mudança perceptível de porcentagem. Publique sempre início, conclusão e cancelamento. No histórico, mantenha as leituras limitadas às entradas necessárias e meça a abertura com o arquivo próximo do teto de 2 MiB antes de alterar seu formato.
2. **Meça blocos e buffers.** Compare 16, 64, 128 e 256 KiB no caminho binário, com buffers reutilizáveis e apenas a janela de dados necessária. Em conexão legada, mantenha o bloco compatível com o teto do frame JSON, que inclui expansão base64 e envelope. Meça operações por MiB, CPU por GiB, memória de pico e latência do controle durante o envio. Avalie separar gravação de cabeçalho e corpo e usar `FlushAsync` conforme o transporte medido. Preserve o flush físico do arquivo no commit.
3. **Poupe passadas em ZIP.** O remetente grava o arquivo temporário inteiro e o relê para formar a oferta SHA-256. Experimente calcular o hash no mesmo fluxo de escrita do ZIP, incluindo seu diretório central, e entregar o manifesto a partir desse mesmo artefato. Preserve o hash antecipado para arquivos comuns quando a oferta depender dele. Compare `Fastest` com armazenamento direto para dados já comprimidos e meça tempo, bytes de rede e disco. Garanta que o cancelamento interrompa preparação, hash e envio, com limpeza do temporário.
4. **Controle tamanhos e retomada.** Aplique o teto de saída ao longo da compactação, inclusive quando um único arquivo domina o ZIP. Verifique espaço temporário e no destino. Meça memória com dezenas de milhares de entradas, já que o ZIP mantém metadados do diretório central. Para parciais, o sidecar é salvo a cada 4 MiB. Compare distâncias de checkpoint e o volume retransmitido, mantendo tamanho e SHA-256 final, nomes sem sobrescrita, publicação atômica e recuperação de queda. Reserve espaço e limite concorrência antes de aceitar muitos recebimentos ao mesmo tempo.
5. **Garanta limpeza após interrupções.** O caminho normal descarta o ZIP ao terminar. Acrescente coleta de temporários órfãos depois de falha de processo ou suspensão, com verificação de que o diretório pertence a um envio realmente encerrado. Teste cancelamento durante a compactação, disco cheio, pasta com junção e duas instâncias. O conteúdo da pasta original deve sobreviver a todos esses casos.

**Pontos de trabalho** [FileSender.cs](../tools/SysGuard/Connect/Files/FileSender.cs#L12) · [FileTransferDriver.cs](../tools/SysGuard/Connect/Files/FileTransferDriver.cs#L79) · [ConnectSession.cs](../tools/SysGuard/Connect/Transport/ConnectSession.cs#L78) · [IncomingTransfer.cs](../tools/SysGuard/Connect/Files/IncomingTransfer.cs#L28) · [StagingFile.cs](../tools/SysGuard/Connect/Files/StagingFile.cs#L138) · [FolderSendArchive.cs](../tools/SysGuard/Connect/Files/FolderSendArchive.cs#L47) · [ConnectStartupCleanup.cs](../tools/SysGuard/Connect/Files/ConnectStartupCleanup.cs#L10)

## Etapa 5 — reduzir conexões e custo em segundo plano

1. Instrumente o papel de cada sessão autenticada. Na amostra havia três conexões estabelecidas. Uma conferência posterior identificou uma conexão de entrada e duas de saída no serviço. O contador de sockets agrupa link persistente, input e trânsito de arquivos. Se os dois PCs mantêm links persistentes redundantes para o mesmo par, adote uma eleição determinística pela identidade autenticada e preserve os canais exclusivos de arquivos e input quando forem úteis. Meça redução de conexões TLS, heartbeats e reconexões. Teste clique simultâneo, TLS, pin, pareamento SAS e revogação.
2. Coalesce tentativas de recuperação enquanto a interface de rede estiver caindo. Preserve backoff e acrescente jitter ou coordenação somente se houver tentativas duplicadas. Use progresso legítimo de sessão como sinal de atividade quando isso mantiver a segurança. Faça qualquer ajuste de intervalo de input sob perda e com medição do tempo de recuperação do ponteiro.
3. Corresponda o autostart à descrição da interface. A opção anuncia que inicia só o agente, mas `--connect-agent --autostart` passa pelo caminho que abre `DevicesForm`. Primeiro defina o ciclo de vida de uma instância por usuário, com UI sob demanda e possibilidade clara de sair. Valide consentimento, link recebido, reinício, menus do Explorer e compatibilidade com a instalação existente. Meça memória e energia do agente sem UI antes de considerar separar executáveis.
4. Limite handshakes simultâneos e concorrência das operações que mais alocam. Reserve capacidade para retorno de controle e fechamento das sessões. Compartilhe trabalhadores onde a medição indicar ganho. Garanta vida útil explícita de sockets, buffers, threads e filas. Em teste prolongado, compare handles, threads e memória por ciclo de fechar/abrir.

**Pontos de trabalho** [PersistentPeerLink.cs](../tools/SysGuard/Connect/Agent/PersistentPeerLink.cs#L32) · [ConnectAgent.cs](../tools/SysGuard/Connect/Agent/ConnectAgent.cs#L480) · [Autostart.cs](../tools/SysGuard/Connect/Core/Autostart.cs#L102) · [ConnectAgentHost.cs](../tools/SysGuard/Connect/ConnectAgentHost.cs#L81)

## Etapa 6 — avaliar somente com evidência do perfil

- **Publicação e inicialização.** Compare o Release dependente do runtime com o pacote self-contained de produção por tempo de abertura, memória estabilizada, I/O de inicialização e espaço em disco. Decida sobre ReadyToRun, extração de arquivo único ou divisão entre agente e UI pelos números do workload real. Mantenha DPAPI, Schannel, WinForms e a compatibilidade de atualização na matriz. Ajustes de GC, trimming e compactação de binário têm custos próprios e precisam de comparação específica. [Configuração de coleta de lixo do .NET](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/garbage-collector)
- **Energia.** Compare tomada e bateria no NOTEWANESSA com brilho, perfil de energia, Wi-Fi e aplicativos equivalentes. Comece por tempo de CPU, despertares, tráfego e I/O correlacionados no WPR. Para afirmar ganho de bateria, compare uma janela longa ou use telemetria de energia adequada.
- **Serviço de bloqueio.** Quando houver instalação de teste, profile `SysGuardSvc`, bandeja e watchdog individualmente em ambiente autorizado. O `GuardEngine` tem um timer de 3 s e caminhos separados de verificação de proteção e consulta de VPN. Meça o peso de leitura do hosts, DNS, políticas e registros de divergência antes de considerar mudanças. Garanta proteção, recuperação após reinício, restauração e status que distingue falha de proteção e VPN.

**Pontos de trabalho** [SysGuard.csproj](../tools/SysGuard/SysGuard.csproj#L5) · [build.ps1](../tools/SysGuard/build.ps1#L91) · [GuardEngine.cs](../tools/SysGuard/Service/GuardEngine.cs#L69)

## Critérios de entrega

| Alvo inicial | Critério de aceitação |
| --- | --- |
| Repouso | Eliminar gravações para presença idêntica e reduzir CPU em pelo menos 20% na mediana repetida, se o ganho exceder a variação entre rodadas. Registrar RAM residente e privada separadamente. |
| Retenção | Memória privada, handles e threads voltam a um patamar estável após as rodadas de aquecimento e 100 ciclos. Cache e filas respeitam os tetos, inclusive em 8 h de observação. Aceite economias de memória privada em repouso que excedam a variação entre rodadas. |
| Controle | Reduzir cauda de latência e idade da fila. Como orçamento inicial em LAN estável, buscar p95 de até 35 ms do movimento à imagem visível, medido com vídeo ou relógios sincronizados. Em falha, a saída local funciona e uma nova travessia volta a capturar. |
| Clipboard | Pico de memória e CPU menores com PNGs grandes. Texto, HTML e imagem circulam nos dois sentidos dentro dos limites do protocolo, com filtro de privacidade e cópia local preservados. |
| Arquivos e pastas | Procurar redução de pelo menos 15% em CPU por GiB nos arquivos grandes, sem perda consistente de vazão. ZIP preserva subpastas, cancelamento limpa temporários e o recebido confere por SHA-256. |
| Regressões e distribuição | Compare com a build anterior nos dois sentidos. Só troque o pacote de referência depois de autotestes, suíte e verificação do Release na LAN real. Guarde o binário anterior para voltar caso haja regressão. |

Para a suíte, use `dotnet build tools/SysGuard/SysGuard.csproj -c Release --no-restore`, compile `tools/SysGuard.Tests/SysGuard.Tests.csproj` e rode seu executável local. O repositório já tem testes de volume, retomada, clipboard, input e integração TCP. Ative separadamente os testes opcionais `SYSGUARD_VOLUME_1GB` e `SYSGUARD_VOLUME_5GB` quando houver espaço. Rode `--selftest` e `--connect-preview --selftest` no pacote candidato e registre as travessias físicas por borda, o retorno e a reentrada entre YSR-PC e NOTEWANESSA. O TCP em loopback serve ao teste de protocolo. A aceitação da interação com o mouse e o clipboard do Windows depende da rodada física.

Comece a implementação pelas etapas 0 e 1. Resolva o crescimento da fila de input antes de alterar codec ou compressão. Use os perfis do notebook para decidir se o ganho seguinte vem mais do clipboard, das transferências ou da operação em segundo plano.
