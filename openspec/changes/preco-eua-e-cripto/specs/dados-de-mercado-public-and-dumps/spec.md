# Delta: dados-de-mercado-public-and-dumps

## ADDED Requirements

### Requirement: Preço observado no catálogo dos EUA e de cripto
O catálogo dos EUA e de cripto SHALL devolver o último preço da fonte, com a hora do negócio e a fonte, lido em lote e guardado. Um preço ilustrativo MUST NOT ser devolvido. Sem preço, a linha SHALL continuar na lista com `price` nulo e o motivo.

#### Scenario: Lista aberta com a fonte disponível
- **WHEN** o catálogo de `eua` ou `cripto` é consultado
- **THEN** cada item traz preço, variação, `source = yahoo` e `asOf`
- **AND** a página inteira custa um pedido para até 20 símbolos

#### Scenario: Nova consulta dentro do prazo
- **WHEN** a lista é aberta de novo antes de o preço vencer
- **THEN** nenhum pedido é feito à fonte

#### Scenario: Fora do pregão
- **WHEN** o mercado está fechado
- **THEN** o preço é o do último fechamento, com a data dele

#### Scenario: Fonte indisponível
- **WHEN** a fonte falha ou não responde a tempo
- **THEN** a lista é devolvida sem preço, com `reason = source_unavailable`

#### Scenario: Símbolo sem preço utilizável
- **WHEN** a fonte responde sem o símbolo, sem a data do negócio ou em outra moeda
- **THEN** só essa linha fica sem preço, com `reason = not_covered`
