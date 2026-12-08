# Execução do plano de desempenho do Guardion Connect

Medições iniciadas em 02/12/2026 no YSR-PC. Windows 11 Home 10.0.26300, 12 processadores lógicos e runtime .NET 10.0.15. Os binários instalados foram preservados. O pacote Release candidato e os dados brutos estão em `C:\Games\GuardionPerf-20261202-220108`.

## Referência em repouso

O processo em uso tinha a janela de Dispositivos aberta. A DLL em execução e a da instalação tinham SHA-256 `603EA45D5BAB81D2CB487310F2078F2D93EDA826078F957A663113854BC5589C`, diferente do hash da auditoria original. As amostras abaixo pertencem à referência disponível durante esta execução. O serviço de bloqueio retornou 1060 ao consultar sua instalação.

| Rodada | Duração entre leituras válidas | CPU (s/min) | Privada, mediana (MiB) | Residente, mediana/pico (MiB) | Threads, mediana | Handles, mediana | Escritas do processo |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 287,20 s | 0,278 | 19,02 | 82,89 / 84,14 | 20 | 683 | 0 |
| 2 | 300,97 s | 0,299 | 19,18 | 83,04 / 85,02 | 20 | 689 | 0 |
| 3 | 301,02 s | 0,249 | 19,15 | 83,23 / 84,04 | 21 | 691 | 0 |

A primeira inicialização do contador de I/O encurtou a janela entre a primeira e a última leitura da rodada 1. O coletor agora inicia o cronômetro após a primeira leitura. Os contadores de escrita são do processo. Atribuição a rotinas e I/O físico dependem de ETW. Uma passada separada de 60 s registrou `System.Runtime` em CSV com `dotnet-counters`, incluindo heap, alocação e pausas de GC. A mediana foi de 11 ocorrências de `SocketException` por intervalo de 3 s. A atribuição dessas exceções a uma rotina específica requer rastreamento.

## Descoberta comparada em loopback

Duas instâncias de broadcast em portas UDP locais, intervalo padrão de 3 s, com um par visível em cada lado. Três rodadas de aproximadamente 30 s por DLL, com ordem alternada e 5 s de aquecimento. O executável de medição e suas consultas ao processo entram no tempo de CPU observado. O candidato desta comparação tinha SHA-256 `5A405E701CDC530B0A273378BED2D48BDE82E60421AF0EE6831CC219449609AB`.

| Métrica | Referência | Candidato |
| --- | ---: | ---: |
| Linhas de presença idêntica por rodada | 20, 20, 20 | 0, 0, 0 |
| Datagramas recebidos por rodada, somando os dois pares | 23, 23, 23 | 24, 24, 25 |
| CPU mediana, s/min | 1,327 | 1,389 |
| Memória privada, mediana das medianas, MiB | 11,63 | 12,13 |
| Memória residente, mediana das medianas / maior pico, MiB | 39,74 / 41,21 | 41,34 / 43,04 |
| Threads, mediana das medianas | 17 | 16 |
| Handles, mediana das medianas | 333 | 338 |

O cenário confirma a eliminação das escritas de log para anúncios repetidos. A CPU candidata ficou dentro da faixa das rodadas de referência, com mediana superior, e a memória também subiu neste ensaio. A meta de economia geral em repouso depende de uma comparação controlada com a janela e a LAN reais.

## Transferência binária comparada

Arquivo sintético de 128 MiB, três rodadas alternadas por DLL, transporte em memória limitado a oito blocos em trânsito e destino em disco local. O hash do arquivo publicado foi conferido em cada execução. A vazão inclui a confirmação do recebimento e a gravação final. Tempo de preparação, TLS e competição real entre rede e controle ficam para a comparação na LAN. O candidato desta série, antes da revisão, tinha SHA-256 `F1BAF4641314BD860B6C4F70FC361419FE318E115289506950D9C7391293AD3F`.

| Bloco | CPU por GiB, ref. / cand. (s) | Vazão ref. / cand. (MiB/s) | Alocação gerenciada ref. / cand. (MiB) | Blocos por arquivo |
| --- | ---: | ---: | ---: | ---: |
| 16 KiB | 2,875 / 3,750 | 353,5 / 329,2 | 256,94 / 129,09 | 8.192 |
| 64 KiB | 3,500 / 2,625 | 302,4 / 334,4 | 256,53 / 128,56 | 2.048 |
| 128 KiB | 3,375 / 3,250 | 309,6 / 345,8 | 256,67 / 128,69 | 1.024 |
| 256 KiB | 2,375 / 2,375 | 373,5 / 388,9 | 256,25 / 128,54 | 512 |

O reaproveitamento do buffer reduziu em aproximadamente metade a alocação medida. Em 16 KiB, a CPU por GiB subiu neste ensaio. Em 64 KiB houve economia local, com três rodadas curtas. O tamanho padrão ficou em 16 KiB enquanto falta medir vazão e latência concorrente do controle em rede.

## Retenção do cache de clipboard

Quatro ofertas sintéticas de 32 MiB, em processos separados, com TTL de 3 s para acelerar a verificação. A referência manteve quatro entradas e aproximadamente 128 MiB de heap adicional mesmo após o TTL, sem tráfego novo. O candidato final manteve duas entradas e aproximadamente 64 MiB. Depois do vencimento, ficaram zero entradas e o heap voltou a cerca de 0,02 MiB acima da leitura inicial. Esse ensaio mede apenas o cache. O pico de CPU e memória para capturar, codificar e renderizar PNG no Windows exige a carga completa.

## Mudanças por etapa

| Etapa | Implementado e observado | Validação pendente |
| --- | --- | --- |
| 0 | Coletor passivo de processo e medidor `Guardion.Connect` com profundidade de fila, idade de movimentos, ACK, eventos descartados e suprimidos, reconexões, bytes de sessão, papéis, atualizações de interface e tamanho do cache. As métricas usam números e papéis fixos. | Repetir a matriz com a referência e o candidato no YSR-PC e NOTEWANESSA. Medir rede, despertares e I/O com ETW quando a atribuição exigir. |
| 1 | Presença renova o TTL sem redesenho quando os dados se repetem. UDP recebe com cancelamento e anuncia sem despertar a cada 100 ms. A interface aplica mudanças por linha, suspende reconstruções periódicas enquanto minimizada e usa índice de endereços pareados. O monitor de tela cheia roda quando clipboard ou recepção de input estão habilitados. | O registro ainda fornece as preferências de privacidade em leitura direta. Um cache depende de invalidação entre processos e de evidência de custo. Lote de log e eventos de janela dependem do perfil de repouso. |
| 2 | Fila de até 128 eventos pendentes, coalescência de movimentos consecutivos e descarte por idade acima de 75 ms. Saída local por saturação, prioridade para liberação e heartbeat e encerramento do canal quando seu fluxo fica incerto. Posição do botão continua no próprio comando. | Limites provisórios. Medir p50 e p95 de latência visível, 100 travessias reais, dois monitores e DPIs distintos, suspensão, perda de Wi-Fi e recuperação pelas teclas e pela borda. |
| 3 | Captura com política e par autorizado, leitura textual limitada, fila de aplicação independente do leitor da sessão e trabalhador STA reutilizável. Cache de ofertas com teto de 64 MiB, expiração por timer e consumo por destinatário. A recepção grande usa um buffer dimensionado pela oferta, SHA-256 incremental e nova checagem de autorização e sequência antes da escrita. | Medir pico de memória e latências com PNGs grandes em ambos os sentidos, clipboard do Windows ocupado e mais de um destinatário físico. |
| 4 | Menos atualizações de progresso, buffer reaproveitado no envio binário, SHA-256 junto com a escrita do ZIP, teto de ZIP por escrita e limpeza de temporários identificados por lease e idade. Recebimento com limite de concorrência, verificação de espaço e preservação do hash do arquivo publicado. | Medir CPU/GiB, vazão e controle concorrente em LAN. Comparar compressão e checkpoints de retomada sob a mesma carga. |
| 5 | Instrumentação dos papéis de sessão, limite de handshakes simultâneos e autostart na bandeja, com Dispositivos sob demanda. A ativação da instância existente e o caminho do Explorer foram exercitados pelo pipe local. | Confirmar reinício, consentimento, fluxo do Explorer e consumo de energia no desktop e no notebook. Eleição de link e coordenação de reconexão dependem do perfil de sockets redundantes. |
| 6 | O pacote local usa o runtime instalado. | Comparação com self-contained e perfis de energia, publicação e SysGuardSvc dependem dos ambientes de teste descritos no plano. |

## Revisão

A revisão independente identificou três pontos corrigidos no candidato final. O hook decodifica rolagem e botões laterais a partir dos dados nativos. Envio e recebimento revalidam a autorização durante a transferência, com a última checagem do destinatário imediatamente antes de publicar o arquivo. A compactação reserva espaço temporário em janelas conforme o ZIP cresce.

O SHA-256 da DLL do pacote final é `7621A669385428EBA75959B1CBC2A63BDC432B0B1420734794FB768598CA521D`.

## Verificação do candidato final

- Build Release do SysGuard concluído com zero erros e zero avisos. O projeto de testes compilou com zero erros e 239 avisos.
- O executável local da suíte reportou 749 casos aprovados e zero falhas, com `SYSGUARD_VOLUME_1GB=1`. O caso de 5 GiB foi executado separadamente com `SYSGUARD_VOLUME_5GB=1` e a mesma DLL final. Ambos conferiram o SHA-256 do arquivo entregue.
- O executável do pacote retornou 0 em `--selftest`, `--connect-preview --selftest` e `--connect-agent --connect-ui-selfcheck --no-cleanup`.
- Os testes automatizados incluíram rajada de 1.000 movimentos, retorno por borda e reentrada em loopback, rolagem com sinal, botões laterais, 100 ciclos por cenário de liberação, heartbeat com clipboard ocupado e revogação durante transferência.

## Amostragem local reproduzível

```powershell
./tools/SysGuard/Measure-ConnectIdle.ps1 -ProcessId <pid> -OutputDirectory <pasta-nova> -Scenario 'YSR-PC | aberto | Wi-Fi | referência'
dotnet-counters collect --process-id <pid> --counters System.Runtime,Guardion.Connect --refresh-interval 3 --format csv --duration 00:00:05:00 --output <arquivo>
```

Rode a coleta de contadores separadamente das amostras passivas. Registre o papel de cada máquina, o meio de rede, a alimentação, o estado do antivírus e as opções do Guardion no rótulo do cenário. Mantenha o binário anterior até a verificação da LAN real.
