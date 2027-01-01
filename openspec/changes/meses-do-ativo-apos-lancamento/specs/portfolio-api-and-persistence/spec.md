## ADDED Requirements

### Requirement: Série mensal preservada após uma escrita
O cálculo publicado por uma escrita na carteira SHALL usar os fechamentos mensais e os desdobramentos já coletados, com a regra da reconciliação, e SHALL NOT consultar fonte externa para obtê-los.

#### Scenario: Compra de outro ativo
- **GIVEN** uma carteira reconciliada, com uma ação cujos meses são estimados por falta de cobertura de proventos
- **WHEN** o titular registra a compra de outro ativo
- **THEN** os meses confirmados, os estimados, o acumulado e o risco da ação continuam os mesmos

#### Scenario: Ativo desdobrado
- **WHEN** a carteira tem um ativo desdobrado e recebe um lançamento de outro ativo
- **THEN** os meses do ativo desdobrado continuam os mesmos da reconciliação

#### Scenario: Ativo sem fechamento guardado
- **WHEN** não há fechamento guardado dentro do prazo da reconciliação
- **THEN** a escrita é concluída e os meses desse ativo ficam sem valor até a reconciliação seguinte
