# Decisões da API

Para quem pergunta "por que é assim?". Ao fim, você sabe que decisões estão em vigor na API e onde cada uma foi tomada.

Cada página tem contexto, opções, decisão e consequências (formato MADR). Os registros abaixo foram escritos em 2027-01-02, depois das decisões: a data de cada um é a da decisão, e a origem aponta o documento ou a mudança de onde ela veio. Quando os documentos não registram as alternativas pesadas na época, a página diz isso.

## Como são numeradas

- **0001 a 0099** seguem a numeração do app. Uma decisão dos dois repositórios tem o mesmo número nos dois, cada página com o seu ponto de vista. Número que falta aqui é decisão só do app.
- **A partir de 0101** são decisões só da API. A faixa separada evita que os dois repositórios disputem o próximo número.

## Com par no app

| Nº | Decisão | Data |
|---|---|---|
| [0002](0002-api-dotnet-unica-porta.md) | API .NET 10 no Cloud Run como única porta para mercado e IA | 2026-12-20 |
| [0003](0003-firestore-nomeado-e-sessao-por-titular.md) | Firestore nomeado e sessão por titular | 2026-12-26 |
| [0004](0004-login-obrigatorio-com-allowlist.md) | Login obrigatório com lista de acesso, sem modo visitante | 2026-12-20 |
| [0006](0006-contratos-num-lugar-so.md) | Contratos num lugar só, conferidos contra a captura da API | 2026-12-29 |

## Só da API

| Nº | Decisão | Data |
|---|---|---|
| [0101](0101-escrita-atomica-com-revisao-e-recibo.md) | Escrita atômica com revisão e recibo | 2026-12-26 |
| [0102](0102-deploy-por-wif-sem-chave.md) | Deploy por WIF, sem chave estática | 2026-12-20 |
| [0103](0103-identidade-de-execucao-separada.md) | Identidade de execução separada da de deploy | 2026-12-26 |
| [0104](0104-ia-com-fallback-sem-analise-falsa.md) | IA com modelo reserva e sem análise falsa | 2026-12-27 |

Conferido em 2027-01-02.
