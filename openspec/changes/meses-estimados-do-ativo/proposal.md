# Proposta: Meses estimados do ativo (API)

## Por quê

A série mensal do ativo deixa sem retorno o mês sem cobertura confirmada de proventos (`gap = income_coverage`). A regra protege a rentabilidade da carteira. Na tela do ativo, porém, a grade mensal fica quase toda com "—", embora o acumulado do mesmo ativo seja publicado como estimado. A API já calcula a taxa de cada um desses meses para chegar ao acumulado e não a publica.

## O que muda

Cada item de `consolidatedSummary.returns.managementScope.instruments` ganha `estimatedMonths`, com a taxa dos meses que a série confirmada deixa vazios por `income_coverage`.

## O que não muda

- A série confirmada (`instruments`, `classes`, `portfolio`), `dailyTwr`, `managementScope.months` e `managementScope.classes`.
- O acumulado do ativo.
- O risco: mês estimado não entra na amostra.

## Impacto

- Especificação: `portfolio-api-and-persistence`.
- Contrato HTTP: um campo novo e um schema novo, sem rota ou status novo. Cliente antigo ignora o campo.
- Dados: o campo entra no documento de retornos já gravado. Documento anterior é lido com a lista vazia até a próxima consolidação. `returns.revision` muda uma vez.
- App: mudança de mesmo nome para ler o campo e atualizar os contratos em `openspec/contracts/`.
- Reversão: a versão anterior ignora o campo no documento gravado.
