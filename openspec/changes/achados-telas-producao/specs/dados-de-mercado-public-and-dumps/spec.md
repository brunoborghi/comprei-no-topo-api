# Delta: dados-de-mercado-public-and-dumps

## ADDED Requirements

### Requirement: Leilão de fechamento na série intradiária
Em intervalo intradiário, a API SHALL juntar à vela anterior o preço que a fonte acrescenta ao fim da série a partir do encerramento do pregão, sem volume e com os quatro preços iguais. O fechamento SHALL ser o do leilão, a máxima e a mínima SHALL incluí-lo e o volume, a abertura e a hora SHALL ser os da vela anterior.

#### Scenario: Ação da B3 depois do pregão
- **GIVEN** uma série de 1 hora cuja última vela é das 16:00 e um ponto às 17:00 sem volume e com preços iguais
- **WHEN** o gráfico é consultado
- **THEN** a série termina na vela das 16:00, com o fechamento do leilão e o mesmo volume

#### Scenario: Pregão aberto ou cripto
- **WHEN** o ponto acrescentado é o preço atual de um pregão aberto ou de um mercado sem fechamento
- **THEN** a série é devolvida como a fonte a publicou

### Requirement: Título dos proventos no calendário
O título de um provento no calendário SHALL usar "Dividendo", "Rendimento" e "Amortização", qualquer que seja o idioma, a caixa ou a acentuação da fonte. O rótulo guardado com o evento SHALL permanecer o da fonte.

#### Scenario: Rótulo em maiúsculas
- **WHEN** a fonte rotula um evento de fundo como "RENDIMENTO"
- **THEN** o título é "Rendimento"

#### Scenario: Rótulo já em português
- **WHEN** a fonte rotula um evento como "Dividendo"
- **THEN** o título é "Dividendo"
