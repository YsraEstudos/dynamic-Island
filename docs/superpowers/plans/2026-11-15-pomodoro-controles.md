# Pomodoro: controles e continuidade

Objetivo: incluir descanso longo opcional, pular e ajustar etapas, confirmação de cancelamento, preparo configurável, pausa por inatividade e suspensão, recuperação de sessão e foco livre.

- Preservar controles e bloqueios Angry, estado existente e arquivos locais.
- Estender o timer e sua previsão, cobrindo ciclos, limites e transições com testes.
- Expor opções e controles na interface existente; descanso longo começa desativado.
- Persistir sessões normais com recuperação explícita; não substituir o estado Angry.
- Tratar inatividade e suspensão sem contabilizar ausência; oferecer retomada explícita.
- Acrescentar foco livre com duração transcorrida e controle de início/parada.
- Verificar testes de domínio, persistência e interface, compilação e fluxos envolvidos.
