# E04 · Consulta de extrato

O contrato de `GET /api/v1/portfolio/ledger` permanece compatível com os clientes anteriores. A política `AllowlistedInvestor` exige a identidade do investidor. O titular vem da sessão. O endpoint traduz filtros inválidos em 400 e a necessidade de reiniciar a consulta em 409 com `ledger_restart_required`. O cliente mantém o extrato privado.

A [E06](leituras-da-carteira.md#extrato-paginado-no-armazenamento) acrescenta paginação no armazenamento para movimentos elegíveis. A descrição abaixo registra a referência da E04, mantida nas consultas integrais.

## Responsabilidades

- `QueryLedgerHandler` recebe `ILedgerReader` e `TimeProvider`. Confere o titular, a cobertura e a revisão da carteira antes de consultar mercado. A data civil continua sendo a de São Paulo.
- `LedgerReader` preserva a leitura completa existente. Para renda e direitos, consulta eventos com paralelismo máximo de quatro, mantém a fonte histórica e busca PTAX quando há moeda americana. A visão de movimentos não pede esse complemento.
- `LedgerQuery.Build` mantém a filtragem, ordenação, identificação da consulta, cursor, cobertura e totais. Uma página curta não reduz o volume de documentos do banco nesta etapa. A medição e a redução desse custo pertencem à E06.
- O Flutter mantém um `LedgerBloc` por abertura do painel. O adaptador HTTP usa titular e geração de sessão. O caso de uso compara a página recebida com a consulta iniciada. Exportar requer completude, contagem idêntica, ausência de cursor residual, sessão válida e máscara desligada. A gravação é responsabilidade da porta de arquivo.

## Verificação e reversão

Executar [os testes de referência](../referencia/contratos.md#reproduzir) e conferir `LedgerQueryTests`. No Flutter, executar `ledger_bloc_test.dart`, `ledger_scope_test.dart`, `ledger_panel_test.dart` e `stage23_acceptance_test.dart`. Comparar movimentos, renda e direitos, inclusive totais desconhecidos, respostas fora de ordem, 409 e exportação após mudança de sessão.

As entregas E03 e E04 têm commits independentes. Para recuar apenas a E04, usar a árvore da E03, conferir contrato e publicar novamente o componente afetado. Preservar as restrições de sessão e a resposta 410 nas operações manuais. Nenhuma migração ou restauração de dados é exigida para o extrato.
