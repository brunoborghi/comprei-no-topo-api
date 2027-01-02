# Proposal: Edição de lançamentos (API)

A tela fica na mudança de mesmo nome em `comprei-no-topo-app`, ainda não aberta.

## Why

A carteira só aceita incluir e excluir um lançamento. Corrigir uma data exige duas operações, com outro ID e um intervalo em que a posição fica errada. A exclusão também aceita linhas que pertencem ao extrato do plano ou a uma importação.

## What Changes

- `PUT /api/v1/portfolio/transactions/{id}` corrige data, tipo, quantidade, preço, total, taxas e notas, em uma revisão e com recibo `edit`. Chave e revisão são obrigatórias.
- `DELETE /api/v1/portfolio/transactions/{id}` recusa com 422 os mesmos lançamentos bloqueados e as mesmas inconsistências.
- O contrato publicado declara as respostas do `DELETE`.

## Impact

- Especificação: `portfolio-api-and-persistence`.
- Acesso: uma rota nova, `AllowlistedInvestor`, `portfolio:write`, `token`.
- Dados: nenhum campo, coleção ou índice novo. Sem migração.
- App: funciona sem alteração. A ação de editar depende da mudança do app.

O desenho completo, as limitações e as decisões pendentes estão em [docs/arquitetura/edicao-de-lancamentos.md](../../../docs/arquitetura/edicao-de-lancamentos.md).
