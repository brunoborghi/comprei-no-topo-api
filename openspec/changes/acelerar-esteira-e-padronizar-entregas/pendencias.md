# Inventário de .NET 10 em 31/12/2026

Base `08f2662`. Há **85 caixas abertas** em 11 mudanças ativas anteriores a esta proposta. Inclui subtarefas. Uma caixa pode pedir confirmação de algo já implementado. Cada ID remete ao texto, aos cenários e às dependências originais. Não some as caixas como defeitos distintos.

P0 cobre risco de acesso, números e integridade. Tratar primeiro quando afetar a entrega. P1 cobre evolução e homologação. Os responsáveis são papéis propostos. Para fechar cada ID, vincular revisão, teste, ambiente, resultado e reversão. Se já foi entregue, confirmar com prova antes de marcar. Se perdeu o objeto, registrar a decisão. Se faltar permissão, fonte ou aparelho, manter impedido com a condição de retomada.

| Ordem | Origem | Abertas | IDs originais | Área | Critério de saída adicional |
|---|---|---:|---|---|---|
| P0 | [edicao-de-lancamentos](../edicao-de-lancamentos/tasks.md) | 1 | 1.7 | Carteira | Conferir contrato, revisão e autorização. Validar edição e exclusão com recibo sem repetir uma ordem. |
| P0 | [homologacao-financeira-fiscal](../homologacao-financeira-fiscal/tasks.md) | 10 | 1.1, 1.2, 1.3, 1.4, 2.1, 2.2, 2.3, 2.4, 3.1, 3.2 | Domínio e revisor | Reconciliar por classe e exercício, conferir titular, documentos, exceções, custo e reversão com revisor independente. |
| P0 | [patrimonio-diario](../patrimonio-diario/tasks.md) | 2 | 1.6, 1.7 | Carteira | Conferir série e indicadores no mesmo recorte e revisão. Não apresentar lacunas como zero. |
| P0 | [pendencias-da-carteira](../pendencias-da-carteira/tasks.md) | 3 | 1.10, 2.5, 2.12 | Carteira | Validar contagem, evidências e filtros depois da reconciliação autorizada. |
| P0 | [previdencia-um-ativo](../previdencia-um-ativo/tasks.md) | 2 | 1.5, 1.6 | Carteira e titular | Comprovar reversão e correspondência por perfil, sem migrar dados automaticamente. |
| P1 | [brapi-acompanhamento](../brapi-acompanhamento/tasks.md) | 7 | 0.5b, 3.1, 3.2, 3.3, 3.4, 3.5, 3.6 | Mercado e alertas | Conferir contrato, autorização e entrega real de teste antes de ativar avisos. Medir atraso e repetição. |
| P1 | [brapi-fonte-principal](../brapi-fonte-principal/tasks.md) | 22 | 1A.4, 1B.0, 1B.1, 1B.2, 1B.3, 1B.4, 1B.5, 1B.6, 1B.7, 2.1, 2.2, 2.3, 2.4, 2.5, 2.6, 2.7, 3.1, 3.2, 3.3, 3.4, 3.5, 3.6 | Mercado | Reconciliar fontes, cotas, proventos e históricos. Respeitar a janela de comparação antes de retirar alternativas. |
| P1 | [brapi-fundamentos](../brapi-fundamentos/tasks.md) | 13 | 0.5, 4.5, 5.4, 5B.1, 5B.2, 5B.3, 5B.4, 5B.5, 5B.6, 6.1, 6.2, 6.3, 6.4 | Dados e Ativos | Confirmar identidade, divergências por indicador, cobertura e decisão sobre fontes antes da retirada. |
| P1 | [limite-do-historico-oficial](../limite-do-historico-oficial/tasks.md) | 1 | 1.4 | Operação | Comprovar executor publicado e coleta sem itens pendentes. |
| P1 | [recargas-e-configuracao](../recargas-e-configuracao/tasks.md) | 20 | 0.9, 1A.1, 1A.2, 1A.3, 1A.4, 1A.5, 1A.6, 1B.3, 1C.1, 1C.2, 1C.3, 1D.4, 1E.1, 1E.2, 1E.3, 1E.4, 1E.5, 2.1, 2.2, 2.3 | Plataforma | Validar intervalos, orçamento, permissão, valores padrão e retomada. Conferir ausência de chamadas duplicadas. |
| P1 | [widget-android](../widget-android/tasks.md) | 4 | 1.6, `openapi.yaml`, 1.7, 1.8 | Mobile e API | Conciliar contrato e permissões, comparar horários e números com o app, testar atualização, privacidade e expiração. |

Para atualizar a lista, na raiz execute `git grep -n -E "^[[:space:]]*- \[ \]" -- "openspec/changes/*/tasks.md" ":!openspec/changes/archive/**" ":!openspec/changes/acelerar-esteira-e-padronizar-entregas/**"`. Reconciliar IDs e vínculos no [plano](tasks.md) antes de arquivar uma origem. A referência de 31/12 permanece no histórico do Git.

## Arquivo anterior à separação

Consultar a seção histórica em `comprei-no-topo-app/openspec/changes/acelerar-esteira-e-padronizar-entregas/pendencias.md`. A API responde pelos aceites financeiros e fiscais. Cada marcação histórica relativa à API deve aparecer na matriz de homologação ou ter justificativa de encerramento.
