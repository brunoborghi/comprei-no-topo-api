# Matriz de acesso

Para quem cria uma rota ou precisa saber quem pode chamar uma. Ao fim, você sabe ler a matriz e o que a mantém igual ao código.

A matriz é o arquivo [`access.csv`](../../src/CompreiNoTopo.Api/Security/access.csv). Ela tem uma linha por método e rota, inclusive os aliases. Esta página não a repete.

## Como ler

| Coluna | O que diz |
|---|---|
| `route` | Método e caminho |
| `policy` | Política exigida |
| `capability` | O que o token precisa poder fazer, como `portfolio:read` ou `admin:write` |
| `validation` | `token`: basta o token válido. `current`: a API confere também, na hora, se a conta continua ativa no Firebase |

| Política | Quem passa |
|---|---|
| Pública | Qualquer pessoa. Só saúde, descoberta e emissão OAuth |
| `AllowlistedInvestor` | Conta verificada que está na lista de acesso |
| `AdminInvestor` | O mesmo, e administrador |
| `MarketJob` | A execução do workflow daquela rota, a partir da `main`. Nenhuma pessoa passa |

Uma rota `current` responde 503 quando o Firebase não confirma a conta. Os critérios para escolher entre `token` e `current` estão em [Segurança](../arquitetura/seguranca.md#quando-a-rota-da-carteira-é-current).

## O que garante

- O arquivo vai dentro do binário, e a API o usa em execução. Não é só documentação.
- A política padrão nega tudo. Uma rota fora da matriz não fica aberta.
- `AccessTests` compara a matriz com as rotas registradas: rota sem linha e linha sem rota reprovam.

Para incluir uma rota, siga [Criar um endpoint](../guias/novo-endpoint.md).

Conferido em 2027-01-02.
