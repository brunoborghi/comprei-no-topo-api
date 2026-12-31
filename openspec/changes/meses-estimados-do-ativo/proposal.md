# Proposta: Meses estimados do ativo (API)

## Por quê

A série mensal do ativo deixa sem retorno o mês sem cobertura confirmada de proventos (`gap = income_coverage`). A regra protege a rentabilidade da carteira. Na tela do ativo, porém, a grade mensal fica quase toda com "—", embora o acumulado do mesmo ativo seja publicado como estimado. A API já calcula a taxa de cada um desses meses para chegar ao acumulado e não a publica.

## O que muda

Cada item de `consolidatedSummary.returns.managementScope.instruments` ganha `estimatedMonths`, com a taxa dos meses que a série confirmada deixa vazios por `income_coverage`.

O risco do ativo passa a completar a amostra com os meses estimados quando os confirmados não chegam a 12. O resultado sai com `estimate = estimated_months` e com o número de meses estimados em `estimatedN`.

## O que não muda

- A série confirmada (`instruments`, `classes`, `portfolio`), `dailyTwr`, `managementScope.months` e `managementScope.classes`.
- O acumulado do ativo.
- O risco da carteira e das classes e a matriz de correlação.

## Impacto

- Especificação: `portfolio-api-and-persistence`.
- Contrato HTTP: dois campos novos (`estimatedMonths` e `estimatedN`), um schema novo e um valor novo em `estimate`, sem rota ou status novo. Cliente antigo ignora o campo.
- Dados: o campo entra no documento de retornos já gravado. Documento anterior é lido com a lista vazia até a próxima consolidação. `returns.revision` muda uma vez.
- App: mudança de mesmo nome para ler os campos e atualizar os contratos em `openspec/contracts/`.
- Reversão: a versão anterior ignora o campo no documento gravado.
