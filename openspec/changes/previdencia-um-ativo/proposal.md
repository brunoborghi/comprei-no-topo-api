# Proposal: Previdência em um ativo (API)

## Why

O extrato do plano era gravado com um ativo por perfil. Depois de uma troca de perfil, a carteira mostrava só o perfil atual: as movimentações e a rentabilidade anteriores ficavam em ativos zerados, fora da lista.

## What Changes

- A fonte `ifm` grava todos os perfis no ticker `PREV-IFM-B3`.
- A troca de perfil dentro de um ticker vira uma linha de ajuste de cotas, sem valor, no dia 1 do mês seguinte à competência.
- A rentabilidade do ativo encadeia as cotas através das trocas.
- A prévia recusa com `stale_rows` um livro gravado no formato anterior, até a migração ser desfeita.

## Impact

- Especificação: `portfolio-api-and-persistence`.
- Contrato HTTP: sem rota, campo ou status novo. `issues[].code` ganha o valor `stale_rows`.
- Acesso: sem alteração.
- Dados: nenhum campo, coleção ou índice novo. Um livro já migrado precisa desfazer a migração e migrar de novo, pelas rotas existentes.
- App: sem alteração obrigatória.

O desenho está em [docs/arquitetura/previdencia-por-cotas.md](../../../docs/arquitetura/previdencia-por-cotas.md), seção 10.
