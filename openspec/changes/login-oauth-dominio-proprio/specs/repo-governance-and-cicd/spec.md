## ADDED Requirements

### Requirement: Domínio do login OAuth configurável
A página de autorização OAuth SHALL usar o domínio de autenticação configurado e, sem configuração, o domínio próprio do produto.

#### Scenario: Sem configuração
- **WHEN** `FIREBASE_AUTH_DOMAIN` está ausente ou vazia no projeto do produto
- **THEN** a página usa `auth.compreinotopo.borghi.dev.br`

#### Scenario: Domínio escolhido
- **WHEN** `FIREBASE_AUTH_DOMAIN` traz um host
- **THEN** a página usa esse host

#### Scenario: Valor que não é um host
- **WHEN** a variável traz esquema, caminho ou porta
- **THEN** o deploy falha antes de criar a revisão
