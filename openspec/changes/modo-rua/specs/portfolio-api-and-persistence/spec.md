# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Configuração do modo rua na conta
As regras do banco nomeado SHALL permitir que só o titular leia e grave `/users/{userId}/safety/street` e `/users/{userId}/trustedNetworks/{networkId}`, com lista fechada de campos, `ownerId` igual ao titular e horas iguais à do servidor. O sal MUST NOT mudar depois de criado, e o documento `safety/street` MUST NOT ser apagado.

#### Scenario: Titular grava a própria configuração
- **GIVEN** o titular A autenticado, com perfil
- **WHEN** A grava `safety/street` com `enabled`, `salt` de 32 hexadecimais e `updatedAt` pela hora do servidor
- **THEN** a gravação é aceita

#### Scenario: Outro titular
- **GIVEN** o titular B autenticado
- **WHEN** B lê ou grava `safety/street` ou `trustedNetworks` de A
- **THEN** a operação é negada

#### Scenario: Sal trocado
- **GIVEN** `safety/street` de A com um sal
- **WHEN** A atualiza o documento com outro sal
- **THEN** a gravação é negada

#### Scenario: Pedido com hora do aparelho
- **GIVEN** o titular A
- **WHEN** A grava um pedido pendente com `pendingAt` diferente da hora do servidor
- **THEN** a gravação é negada

#### Scenario: Rede com pontos demais
- **GIVEN** o titular A
- **WHEN** A grava uma rede com 13 itens em `points`
- **THEN** a gravação é negada

#### Scenario: Campo a mais
- **GIVEN** o titular A
- **WHEN** A grava uma rede com um campo `ssid`
- **THEN** a gravação é negada

#### Scenario: Nome de ponto
- **GIVEN** uma rede do titular com dois pontos
- **WHEN** ele grava um nome para um dos pontos, em `pointLabels`
- **THEN** a gravação é aceita
- **AND** um nome para um ponto que não está na rede é recusado

### Requirement: Push sem dado da carteira com o modo rua ligado
Para um titular com o modo rua ligado, a API SHALL enviar o push com título e corpo genéricos, sem ticker, preço, percentual ou valor, e sem `ticker` nos dados da mensagem. O aviso guardado em `notices` SHALL continuar completo. Se o estado do modo não puder ser lido, a API SHALL enviar o texto genérico.

#### Scenario: Alerta de preço com o modo ligado
- **GIVEN** um titular com o modo rua ligado e um alerta de preço que dispara
- **WHEN** o push é enviado
- **THEN** o título é "Um alerta seu disparou" e o corpo é "Abra o app para ver."
- **AND** os dados trazem `alertId` e `noticeId`, sem `ticker`
- **AND** o aviso em `notices` traz o ticker e o preço

#### Scenario: Provento com o modo ligado
- **GIVEN** um titular com o modo rua ligado e um provento anunciado
- **WHEN** o push é enviado
- **THEN** o título é "Há provento novo" e o corpo é "Abra o app para ver."

#### Scenario: Modo desligado
- **GIVEN** um titular com o modo rua desligado ou sem o documento
- **WHEN** o push é enviado
- **THEN** o título e o corpo são os de antes desta mudança

#### Scenario: Estado ilegível
- **GIVEN** uma falha ao ler `safety/street`
- **WHEN** o push é enviado
- **THEN** o texto é o genérico

### Requirement: Retrato do widget bloqueado com o modo rua ligado
Para um titular com o modo rua ligado, `GET /api/v1/portfolio/widget` SHALL responder `200` com `locked: true` e `asOf`, sem nenhum campo da carteira e sem ler a carteira. Com o modo desligado, a resposta SHALL trazer `locked: false` e o retrato sem outra alteração. Se o estado do modo não puder ser lido, a rota SHALL responder `503`, sem ler a carteira, e MUST NOT responder `locked: true`.

#### Scenario: Modo ligado
- **GIVEN** um titular com o modo rua ligado
- **WHEN** o cliente lê o retrato
- **THEN** a resposta traz `locked: true` e `asOf`, sem `day`, `week`, `wealth`, `movers`, `income` nem `cards`

#### Scenario: Modo desligado
- **GIVEN** um titular com o modo rua desligado
- **WHEN** o cliente lê o retrato
- **THEN** a resposta traz `locked: false` e os mesmos campos de antes

#### Scenario: Estado ilegível na rota
- **GIVEN** uma falha ao ler `safety/street`
- **WHEN** o cliente lê o retrato
- **THEN** a resposta é `503`, sem dado da carteira e sem cache

#### Scenario: Nada mudou
- **GIVEN** um titular com o modo ligado e um cliente com o `ETag` do estado bloqueado
- **WHEN** o cliente lê o retrato com `If-None-Match`
- **THEN** a resposta é `304`
