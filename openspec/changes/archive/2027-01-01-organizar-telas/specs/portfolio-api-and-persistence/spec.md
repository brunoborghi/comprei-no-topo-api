# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Regras do Firestore aceitam a organização das telas
As regras do Firestore nomeado MUST aceitar `layout` como campo opcional do perfil do titular, alterável só por ele e só em atualização. O campo MUST ser um mapa com `v` inteiro e, opcionalmente, `phone`, `large` e `nav`. `phone` e `large` MUST ser mapas de até 64 chaves formadas por letras minúsculas, dígitos, hífen e ponto. `nav` MUST aceitar só `order`, lista de até 16 textos, e `bar`, lista de exatamente 4 textos. As regras MUST validar o campo só quando ele muda.

#### Scenario: Titular grava a organização de uma tela
- **GIVEN** um `/users/{uid}` existente, sem `layout`
- **WHEN** o titular autenticado grava `layout.v` igual a 1 e uma superfície em `layout.large`
- **THEN** as regras aceitam a atualização
- **AND** os demais campos do perfil continuam como estavam

#### Scenario: Perfil sem o campo
- **GIVEN** um perfil antigo, sem `layout`
- **WHEN** o titular lê o perfil ou atualiza o tema
- **THEN** as regras aceitam

#### Scenario: Forma recusada
- **WHEN** o titular grava `layout` sem `v`, com chave fora de `v`, `phone`, `large` e `nav`, com 65 superfícies numa forma, com chave de superfície em maiúsculas ou com `nav.bar` de 5 itens
- **THEN** as regras recusam a gravação

#### Scenario: Outro titular
- **WHEN** outra conta, um visitante ou uma conta com e-mail não verificado tenta ler ou gravar o `layout` de um titular
- **THEN** as regras recusam

#### Scenario: Restaurar tudo
- **GIVEN** um perfil com `layout`
- **WHEN** o titular apaga o campo
- **THEN** as regras aceitam

#### Scenario: Criação do perfil
- **WHEN** o perfil é criado já com `layout`
- **THEN** as regras recusam a criação

### Requirement: Organização das telas dentro do limite das regras
A validação de `layout` MUST ter custo fixo e MUST NOT fazer a maior gravação permitida do perfil passar do limite de expressões por pedido.

#### Scenario: Maior perfil
- **GIVEN** um perfil com o máximo de degraus, fechamentos, notas, listas e um `layout` com 64 superfícies em cada forma
- **WHEN** o titular troca uma superfície ou fecha um mês
- **THEN** as regras aceitam a gravação
