# Design: Edição de lançamentos (API)

O desenho completo está em [docs/arquitetura/edicao-de-lancamentos.md](../../../docs/arquitetura/edicao-de-lancamentos.md). Aqui ficam as escolhas.

- **`PUT` com todos os campos.** Um corpo parcial não distingue "apagar a quantidade" de "não enviei". Campo ausente ou desconhecido é 400.
- **Mesmo ID.** Ajustes fiscais e links usam o ID. Excluir e incluir em uma transação quebraria os dois.
- **422 para regra, 409 para revisão.** O app já trata 422 como recusa definitiva e 409 `portfolio_conflict` como carteira desatualizada.
- **Comparar antes e depois.** Recusar pelo estado absoluto impediria corrigir um livro que já tem uma venda a descoberto.
- **Recálculo único.** Inclusão e edição chamam o mesmo método, para publicar os mesmos números.
- **Blocos diários em duas etapas.** O bloco leva o nome da última linha. Os nomes dos dias afetados são liberados antes de serem ocupados, para a linha poder mudar de dia.
