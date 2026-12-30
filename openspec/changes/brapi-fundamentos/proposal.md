# Proposta: Fundamentos pela BRAPI (API)

## Por quê

Com a BRAPI Pro, a API passa a ter por contrato o que hoje calcula, raspa ou não tem:

- `GET /api/market/financials/{ticker}` devolve 404 em produção desde que a fonte de arquivos foi aposentada. A aba Resultados do app está vazia.
- Indicadores vêm de cálculo próprio (CVM e B3) e de raspagem de três sites, por expressão regular, com bloqueio de 6 horas a cada recusa.
- EV/EBITDA, vacância e cap rate chegam vazios ao app. A vacância de um fundo é renovada à mão em `appsettings.json`.
- O buscador do app baixa um perfil por ativo, 4 por vez, e filtra no aparelho.
- A concentração da carteira conta um ETF como uma posição só.

O estudo está em `openspec/changes/brapi-fonte-principal/estudo.md`.

## O que muda

- **Resultados.** `/financials/{ticker}` volta a responder, com DRE, balanço e fluxo de caixa anuais (10 anos) e trimestrais, e a data de entrega de cada período.
- **FII.** Rota nova `/fii/{ticker}`: indicadores, P/VP e DY mês a mês, vacância, imóveis e alocação.
- **Buscador.** Rota nova `/screener`: filtros e ordenação no servidor, para ações e FIIs.
- **Exposição real.** Rota nova `/api/v1/portfolio/exposure`: peso da carteira por empresa, setor e país, abrindo ETFs e fundos.
- **Indicadores.** A BRAPI vira a primeira fonte de `/fundamentals/{ticker}` e `/portfolio/fundamentals`. O cálculo próprio confere. A raspagem roda 14 dias em paralelo, gera relatório e é desligada.
- A análise de ativo por IA volta a receber as demonstrações.

## O que não muda

- `OfficialIndicators.Restricted` continua valendo para qualquer fonte.
- Indicador sem fórmula comprovada continua indisponível: ROIC não é derivado do ROE; cap rate e FFO yield ficam ausentes, porque a BRAPI não os publica.
- EUA e BDR continuam pela SEC; cripto e Tesouro, pelas fontes atuais.
- Nenhum saldo, quantidade ou peso do titular sai do servidor. A exposição é calculada aqui, com a composição pública de cada fundo.

## Dependências

- `brapi-fonte-principal` Onda 0 publicada (cliente, orçamento, catálogo).
- App: mudança de mesmo nome. Cada onda do app depende da onda de mesmo número da API.
- A Onda 0 desta mudança é dona dos arquivos de contrato e de registro; `brapi-acompanhamento` Onda 0 vem depois dela.

## Riscos

- **Números diferentes dos atuais.** A BRAPI calcula sobre 12 meses móveis e o cálculo próprio pode usar o último exercício. O relatório de 14 dias mede isso antes de desligar qualquer coisa; indicador com mediana de diferença acima de 5% não troca de fonte sem decisão do titular.
- **Dado de FII com atraso.** Imóveis e carteira são trimestrais e chegam meses depois. Toda leitura leva a data de referência.
- **Composição aproximada.** A composição de fundo vem do informe mensal da CVM. A resposta traz a cobertura e a data.
- **Cota.** Demonstrações e detalhe de FII são da classe `detail`, a primeira a parar quando a cota do mês cai abaixo de 10%.
