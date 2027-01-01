# Delta: platform-settings

## ADDED Requirements

### Requirement: Catálogo fechado de configurações
A API SHALL manter um catálogo fechado de chaves de configuração, cada uma com tipo, padrão, mínimo e máximo, e SHALL recusar qualquer chave fora dele. Nenhum segredo SHALL fazer parte do catálogo.

#### Scenario: Chave desconhecida
- **GIVEN** um administrador autenticado
- **WHEN** ele envia uma alteração com uma chave que não está no catálogo
- **THEN** a API responde `422` com o código `unknown_key`
- **AND** nenhum valor é gravado

#### Scenario: Valor fora do limite
- **GIVEN** a chave `market.quote.openSeconds`, com mínimo 60
- **WHEN** o administrador envia o valor 10
- **THEN** a API responde `422` com `below_min` e o mínimo aceito
- **AND** as demais alterações do mesmo pedido também não são gravadas

### Requirement: Precedência e leitura da configuração
A API SHALL resolver cada chave nesta ordem: valor gravado na plataforma, variável de ambiente correspondente, padrão do código. A API SHALL reler a configuração em até 60 segundos, sem reinício, e SHALL manter o último valor lido quando a leitura falhar.

#### Scenario: Alteração sem deploy
- **GIVEN** `brapi.dailyBudget` sem valor na plataforma e 12000 no ambiente
- **WHEN** o administrador grava 8000
- **THEN** em até 60 segundos o teto do dia passa a ser 8000 em todas as instâncias

#### Scenario: Armazenamento indisponível
- **GIVEN** a configuração já lida e o Firestore indisponível
- **WHEN** vence o prazo de releitura
- **THEN** a API continua com os valores lidos por último

#### Scenario: Plataforma ignorada
- **GIVEN** `CONFIG_SOURCE=env` na revisão em execução
- **WHEN** a API resolve qualquer chave
- **THEN** o valor vem do ambiente ou do padrão
- **AND** uma tentativa de alteração responde `409` com o motivo

### Requirement: Alteração auditada e sem perda
Toda alteração de configuração SHALL exigir papel de administrador com a conta revalidada, SHALL informar a revisão em que se baseia e SHALL registrar quem alterou, quando, o valor anterior e o novo.

#### Scenario: Duas alterações concorrentes
- **GIVEN** dois administradores com a revisão 7 aberta
- **WHEN** o primeiro grava e o segundo envia sua alteração baseada na revisão 7
- **THEN** o segundo recebe `409` e nada é sobrescrito

#### Scenario: Volta ao padrão
- **WHEN** o administrador envia `null` para uma chave
- **THEN** a chave deixa de ter valor na plataforma e passa a valer o ambiente ou o padrão
- **AND** o histórico registra a mudança

#### Scenario: Investidor sem papel de administrador
- **WHEN** um investidor liberado chama uma rota de `/api/v1/admin/config`
- **THEN** a API recusa com o erro de permissão já usado nas rotas de administração

### Requirement: Configuração entregue ao app
A API SHALL entregar a qualquer investidor liberado apenas as chaves marcadas para o cliente, junto com a revisão e o estado dos mercados, e SHALL permitir revalidação por `ETag`.

#### Scenario: Chave só do servidor
- **WHEN** o app lê `GET /api/v1/config`
- **THEN** a resposta não traz tetos da BRAPI, modelos de IA nem listas de acesso

#### Scenario: Nada mudou
- **GIVEN** o app com a `ETag` da última leitura
- **WHEN** ele lê de novo sem que a revisão ou o estado dos mercados tenha mudado
- **THEN** a API responde `304`

### Requirement: Acesso editável sem tranca
A API SHALL aceitar e-mails liberados e administradores gravados na plataforma, somados aos do deploy. Os do deploy SHALL valer sempre, e um administrador SHALL NOT conseguir remover o próprio acesso.

#### Scenario: Novo e-mail liberado
- **GIVEN** um e-mail fora das listas
- **WHEN** o administrador o inclui em liberados
- **THEN** em até 60 segundos `GET /api/auth/me` desse e-mail responde `200`

#### Scenario: Remover a si mesmo
- **WHEN** o administrador envia a lista de administradores sem o próprio e-mail
- **THEN** a API responde `422` e a lista não muda

#### Scenario: Administrador do deploy
- **GIVEN** um e-mail em `ADMIN_EMAILS`
- **WHEN** a plataforma grava uma lista de administradores sem ele
- **THEN** ele continua administrador

#### Scenario: Administrador sem acesso liberado
- **WHEN** o administrador grava em administradores um e-mail que não está liberado
- **THEN** a API responde `422` com `cross_check` e a lista não muda

#### Scenario: Listas da plataforma ausentes ou ilegíveis
- **GIVEN** uma instância que ainda não leu as listas da plataforma
- **WHEN** o documento não existe ou não pode ser lido
- **THEN** valem só as listas do deploy

### Requirement: Acesso direto ao banco do app
As regras do banco do app SHALL aceitar a conta com e-mail verificado que esteja na lista do deploy ou na lista de liberados da plataforma, sempre limitada aos próprios dados. Nenhum cliente SHALL ler ou gravar as listas de acesso ou a configuração.

#### Scenario: Liberado só pela plataforma
- **GIVEN** um e-mail verificado fora da lista do deploy
- **WHEN** o administrador o inclui em liberados
- **THEN** essa conta lê e grava os próprios dados no banco do app
- **AND** continua sem acesso aos dados de outro titular

#### Scenario: Removido da plataforma
- **GIVEN** uma conta liberada só pela plataforma
- **WHEN** o administrador a remove e a API confirma
- **THEN** o pedido seguinte dessa conta ao banco do app é negado, mesmo com o token em curso

#### Scenario: Remoção sem resposta do banco do app
- **GIVEN** o banco do app indisponível para a API
- **WHEN** o administrador remove um e-mail de liberados
- **THEN** a API responde `503` e a lista não muda

#### Scenario: Lista ausente no banco do app
- **WHEN** a lista da plataforma não existe no banco do app ou não tem o campo de liberados
- **THEN** vale só a lista do deploy

#### Scenario: Cliente altera as listas
- **WHEN** qualquer conta tenta ler ou gravar `system/access` ou `system/config` pelo SDK
- **THEN** o pedido é negado

### Requirement: Histórico de consumo
A API SHALL guardar por 90 dias o consumo diário da BRAPI por classe de uso e o uso diário da IA por rota e modelo, e SHALL NOT guardar nesse histórico texto enviado à IA nem recebido dela. Esta proibição vale para o histórico de consumo. A guarda da resposta personalizada, só por titular, é tratada em `ai-orchestration` e `investor-insights`.

#### Scenario: Virada do dia
- **GIVEN** requisições contadas no dia D
- **WHEN** começa o dia D+1 em UTC
- **THEN** o dia D continua disponível em `GET /api/v1/admin/usage/brapi`, com enviados e recusados por classe

#### Scenario: Chamada de IA com reserva
- **WHEN** uma análise é atendida pelo modelo de reserva
- **THEN** o dia registra uma chamada, uma reserva e os tokens informados pelo modelo
- **AND** nenhum trecho da entrada ou da saída é gravado
