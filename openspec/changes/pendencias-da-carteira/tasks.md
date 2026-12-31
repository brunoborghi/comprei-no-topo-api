# Tasks: Pendências da carteira (API)

Ler `proposal.md` e `design.md` desta pasta antes de começar. Os itens 2.7 a 2.11 são do app e estão na mudança de mesmo nome em `comprei-no-topo-app`. Cada onda é um PR. Nenhum ticker, saldo ou valor do titular entra em arquivo versionado.

Aceite comum da API: `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, `node tools/architecture/check.cjs`, build Release sem avisos e testes unitários 100% verdes, sem alterar expectativa existente.

## 1. Onda 1 · Proventos e preços que faltam (API)

- [x] 1.1 Diagnóstico de D1.0: parcela gêmea, bonificação, brapi ausente e preço diário. Escrever `diagnostico.md` e atualizar a coluna "Estado" de `proposal.md`. Se um achado contrariar o design, ajustar o design antes de seguir.
- [x] 1.2 Testes de D1.1 e parcelas por data de pagamento no canonicalizador; identificador do calendário com a data de pagamento.
- [x] 1.3 Testes de D1.2 e versão de reposição no documento de histórico, com expiração escalonada; rótulo sem acento.
- [x] 1.4 Testes de D1.3: uma consulta ao brapi por ativo por dia, orçamento por reconciliação, falha por fonte, pausa no `429`, formato por ticker e `RecordDate` a partir de `lastDatePrior`.
- [x] 1.4a Quando a cota permitir: ler a resposta do brapi para a ação com bonificação e fechar o item 2 de `diagnostico.md`.
- [x] 1.5 Testes de D1.4 e data de pagamento por evidência e por arquivo importado, com os códigos `payment_date_evidence` e `reference_payment_date`.
- [x] 1.6 D1.5: `incomeBook.rightsTotal` e `incomeBook.unresolved`; `fire.income.unresolved` pelo histórico inteiro.
- [x] 1.7 Testes de D1.6 e preço diário de Tesouro e de cripto no retorno diário.
- [x] 1.8 Contrato: atualizar `openspec/contracts/openapi.yaml` no app com os campos e códigos novos, no mesmo ciclo do PR da API.
- [x] 1.9 Aceite comum da API. Rodado junto com o da Onda 2, sobre o código das duas.
- [ ] 1.10 Depois de publicado e com o pedido do titular: reconciliação e contagem de `design.md` (Validação) em `validacao.md`. Contagem feita em 30/12/2026; faltam as duas medidas do brapi.

## 2. Onda 2 · Pendências honestas

Depende da Onda 1 publicada.

- [x] 2.1 Testes de D2.1 e contagem só em dia de pregão do mercado do ativo; dia corrente fora.
- [x] 2.2 Testes de D2.2 e comparação de proventos com janela de data e tolerância de valor.
- [x] 2.3 Testes de D2.3: `known_payments_only` condicional, `tax` só com alíquota maior que zero, `ptax` só no mês da compra, `rdb_gross_cdi` por mês, mapa `evidence`, mês `verified`, `lastPtaxDate` pelo fim da série.
- [x] 2.4 Testes de D2.4 e `income_coverage` por ticker e só no período com posição.
- [ ] 2.5 Contrato: `evidence`, `verified` no retorno diário e a nova leitura de `lastPtaxDate` em `openspec/contracts/openapi.yaml` do app.
- [x] 2.6 Aceite comum da API. As expectativas que D2.1, D2.2 e D2.3 mudam estão listadas no PR, com o motivo.
- [x] 2.7 Testes e regra de D2.3 para o ativo presente no arquivo de proventos: aviso só no mês que o arquivo não confirma.
- [x] 2.8 Testes e regra de D2.3 para `investidor10_payments`, `monthly_quote`, `rdb_gross_cdi` e `contract_curve`: `evidence` quando o mês está provado, `estimates` quando ainda pode mudar.
- [ ] 2.12 Depois de publicado e com o pedido do titular: reconciliação e contagem final em `validacao.md` (era parte da 2.11). Contagem feita em 30/12/2026; faltam as duas medidas do brapi.
