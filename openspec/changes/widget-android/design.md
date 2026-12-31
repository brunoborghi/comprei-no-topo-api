# Design: Widget Android (API)

## D1. Rota

`GET /api/v1/portfolio/widget`, no grupo de `PortfolioEndpoints`, com o mesmo Bearer e a mesma lista de acesso. Sem parâmetros. A carteira e a série diária vêm do que já está guardado. A cotação do dia vem de `QueryMarketQuotes`, com o cache que já existe (cerca de 2 minutos com o pregão aberto e 30 fora dele).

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

- `session.state`: `open`, `closed` (dia com pregão, fora do horário) ou `holiday` (sem pregão). `FixedIncomeYieldEngine.IsBusinessDay`, usado por `DailyTwr`, serve de reserva, mas não basta: é calendário bancário, trata 24 e 31 de dezembro como dia útil e não conhece sessão parcial. `BrapiClient.CalendarAsync` já lê feriado de bolsa e sessão parcial (`exchange_holiday`, `partial_session`) e hoje ninguém o chama.
- `day`: variação do patrimônio contra o fechamento de `basisDate`, descontado o fluxo líquido do dia, como o retorno diário. `partial` verdadeiro quando algum ativo com peso não tem cotação do dia. Sem cotação nenhuma, `day` vem nulo.
- `week`: do fechamento da última sexta com pregão até `asOf`.
- `wealth.series`: os últimos 30 dias corridos da série diária, um ponto por dia. `isNewPeak` verdadeiro quando o maior patrimônio é o de hoje. O alfinete do widget fica no maior patrimônio da janela, como no gráfico diário da Visão geral (`overview_history.dart`).
- `movers.up` e `movers.down`: o maior e o menor `dailyChangePct` entre as posições com variação do dia. `top`: até três posições por variação absoluta, para o tamanho 4 × 3. Empate desempata pelo maior peso.
- `income`: cópia do que a carteira já publica. `today` lista pagamentos e datas-com da carteira no dia de `asOf`.
- `cards`: os identificadores são `agenda` (antes da abertura), `movers` (pregão), `income` (depois do fechamento), `week` (dia sem pregão) e `peak` (quando `isNewPeak`). A janela vem em UTC. Cartão sem dado não entra na lista.

## D3. Variação do dia da carteira

Cálculo novo, no domínio da API. Não há regra anterior a migrar: em 31/12/2026 a leitura do código mostrou que `portfolio_valuation_service.dart` (app) só ordena ativos pela variação de cada um.

- **Base:** o saldo do último dia da série diária guardada (`basisDate`).
- **Hoje:** a mesma carteira pela cotação do dia, com o fluxo líquido do dia descontado.
- **Ativo sem cotação diária** (renda fixa, Tesouro, previdência): entra com o saldo da base, sem variação. Isso não liga `partial`.
- **Ativo em dólar:** a variação da cotação é na moeda do ativo. O câmbio do dia entra no valor em reais, e o cálculo diz qual taxa usou.
- **`partial`:** só quando um ativo que deveria ter cotação do dia não tem.

## D4. Cache

`Cache-Control: private, max-age=300`. A resposta leva `ETag` pela revisão da carteira e por `asOf`, e a rota responde `304` quando nada mudou.

## Perguntas em aberto

- **Q-02. Câmbio do dia.** A série diária converte pela PTAX, publicada depois do meio-dia. Durante o pregão, o dólar do dia vem da cotação. **Recomendação:** usar a cotação durante o dia e aceitar a pequena diferença quando a PTAX entrar.

Q-01 (alfinete) foi respondida em 31/12/2026: ele marca o maior patrimônio, que a API já publica. Nenhuma regra nova.
