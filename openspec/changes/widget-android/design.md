# Design: Widget Android (API)

## D1. Rota

`GET /api/v1/portfolio/widget`, no grupo de `PortfolioEndpoints`, com o mesmo Bearer e a mesma lista de acesso. Sem parâmetros. A resposta é montada do documento da carteira e da série diária já guardados: a rota não chama fonte de mercado.

## D2. Resposta

```json
{
  "asOf": "2026-12-30T17:32:00Z",
  "revision": 412,
  "session": { "state": "open", "tradingDate": "2026-12-30", "nextChangeAt": "2026-12-30T20:00:00Z" },
  "day": { "pct": 1.24, "brl": 2284.10, "basisDate": "2026-12-29", "partial": false },
  "week": { "pct": 2.06, "brl": 3741.90, "from": "2026-12-28" },
  "wealth": {
    "series": [{ "date": "2026-12-01", "brl": 181200.00, "estimated": false }],
    "peak": { "brl": 190400.00, "date": "2026-12-12" },
    "fromPeakPct": -3.18,
    "isNewPeak": false
  },
  "movers": { "up": { "ticker": "WEGE3", "pct": 3.10 }, "down": { "ticker": "PETR4", "pct": -1.42 }, "top": [] },
  "income": {
    "upcomingTotalBrl": 318.40,
    "next": { "ticker": "ITUB4", "date": "2027-01-03", "netBrl": 42.10 },
    "today": [{ "ticker": "ITUB4", "kind": "payment", "netBrl": 42.10 }]
  },
  "cards": [
    { "id": "movers", "from": "2026-12-30T13:00:00Z", "to": "2026-12-30T20:00:00Z", "priority": 10 }
  ]
}
```

Os valores do exemplo são inventados. Regras:

- `session.state`: `open`, `closed` (dia com pregão, fora do horário) ou `holiday` (sem pregão). O calendário é o que `DailyTwr` já usa para dia de pregão.
- `day`: variação do patrimônio contra o fechamento de `basisDate`, descontado o fluxo líquido do dia, como o retorno diário. `partial` verdadeiro quando algum ativo com peso não tem cotação do dia. Sem cotação nenhuma, `day` vem nulo.
- `week`: do fechamento da última sexta com pregão até `asOf`.
- `wealth.series`: os últimos 30 dias corridos da série diária, um ponto por dia. `isNewPeak` verdadeiro quando o maior patrimônio é o de hoje.
- `movers.up` e `movers.down`: o maior e o menor `dailyChangePct` entre as posições com variação do dia. `top`: até três posições por variação absoluta, para o tamanho 4 × 3. Empate desempata pelo maior peso.
- `income`: cópia do que a carteira já publica. `today` lista pagamentos e datas-com da carteira no dia de `asOf`.
- `cards`: os identificadores são `agenda` (antes da abertura), `movers` (pregão), `income` (depois do fechamento), `week` (dia sem pregão) e `peak` (quando `isNewPeak`). A janela vem em UTC. Cartão sem dado não entra na lista.

## D3. Onde mora a variação do dia

A soma por peso sai de `portfolio_valuation_service.dart` (app) para o domínio da API, com os mesmos casos de teste. A tarefa 1.2 começa por ler a regra do app e escrever os testes com os casos de lá. Se a regra do app tiver um caso que a API não consegue reproduzir com o que guarda, a tarefa para e vira pergunta.

## D4. Cache

`Cache-Control: private, max-age=300`. A resposta leva `ETag` pela revisão da carteira e por `asOf`, e a rota responde `304` quando nada mudou.

## Perguntas em aberto

- **Q-01. Alfinete.** O estudo visual desenha o alfinete numa compra perto da máxima do período. A regra que decide "perto da máxima" hoje é do gráfico do app. **Recomendação:** publicar `wealth.pin` (data da compra) só se a tarefa 1.1 confirmar que a regra pode ser calculada na API com o livro; senão, a primeira versão sai sem alfinete.
