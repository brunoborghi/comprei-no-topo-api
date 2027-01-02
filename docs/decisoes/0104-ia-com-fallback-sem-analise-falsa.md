# 0104 · IA com modelo reserva e sem análise falsa

Para quem mexe nas rotas de IA. Ao fim, você sabe o que a API responde quando o modelo falha e por que ela nunca preenche o texto sozinha.

- **Estado:** em vigor
- **Data:** 2026-12-27. Os modelos atuais foram definidos em 2026-12-29
- **Origem:** [especificação `ai-orchestration`](../../openspec/specs/ai-orchestration/spec.md), [validação da resposta do provedor](../arquitetura/dependencias-dos-endpoints.md#auditoria-funcional--resposta-do-provedor-de-ia) e a mudança [jornada-de-ia](../../openspec/changes/jornada-de-ia/design.md)

## Contexto

Os modelos gratuitos recusam pedidos em horário de pico e às vezes devolvem corpo incompleto. A pessoa lê o texto para pensar sobre dinheiro. Uma análise genérica com cara de análise real é pior do que nenhuma.

## Opções

1. **Um modelo só,** e erro quando ele falha.
2. **Modelo reserva,** e erro explícito quando os dois falham.
3. **Texto pronto ou resposta antiga** quando a IA não responde.

## Decisão

Opção 2. A API tenta o modelo principal e, na falha passageira, o reserva. O principal fica em pausa por alguns minutos antes de nova tentativa. A resposta informa o modelo usado e se foi o reserva.

Se nenhum responde, ou se o corpo vem fora do formato pedido, a rota devolve 502 ou 503. Nada é completado, e a resposta anterior não é reaproveitada.

## Consequências

- O app precisa de um estado de "IA indisponível" em cada tela que a usa.
- Faltar dado para analisar é uma resposta válida, marcada como dado insuficiente. Não é erro nem convite para inventar.
- Resposta personalizada não entra em cache global, e o prompt não vai para o log.
- Recusa da chave pelo Google é falha do servidor: responde 503, e nunca 403, para não parecer falta de acesso da pessoa.
- Trocar de modelo é configuração, não código. Ver [Modelos da IA](../guias/deploy.md#5-modelos-da-ia).

Conferido em 2027-01-02.
