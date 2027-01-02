# Operar as rotinas

Para quem liga, desliga ou confere as coletas agendadas. Ao fim, você sabe que workflow chama cada coleta, como pausar uma fonte e o que olhar no resultado.

O desenho do executor, as reservas e a reversão estão em [Rotinas](../arquitetura/rotinas.md). As identidades de cada workflow estão em [Segurança](../arquitetura/seguranca.md).

## Fluxo de investidores da B3

O deploy deste projeto habilita a coleta autorizada do [Boletim Diário da B3](https://arquivos.b3.com.br/bdi/tabelas). Em outros ambientes, habilite `Market__BdiEnabled=true` somente com autorização da B3. Para desligar no Cloud Run, defina a variável de repositório `BDI_ENABLED=false` e publique novamente. A variável de repositório `DISABLED_MARKET_ADAPTERS=flow` pausa a coleta de todas as fontes de fluxo e mantém a leitura do histórico. Ela vale depois de publicar a API e o executor: ver [como desligar uma fonte](../arquitetura/rotinas.md#desligar-uma-fonte-de-mercado).

- `sync-investor-flow.yml` dispara após deploy bem-sucedido da main, às 21h35 de segunda a sexta e às 7h35 de terça a sábado (Brasília), além da execução manual. Usa a identidade OIDC exclusiva do workflow em `main` para `POST /api/v1/admin/market/sync-investor-flow`.
- A tabela `SharesInvesVolum` informa compras e vendas acumuladas no mês em milhares de reais. A data efetiva vem do texto da tabela, geralmente dois dias úteis antes do boletim. O saldo de cada pregão é a diferença dos saldos acumulados consecutivos dividida por mil. O primeiro pregão do mês parte de zero. Sem a base anterior, o dia é omitido. O campo `othersMn` inclui instituições financeiras e outros.
- O documento `market/shared/investorFlow/daily` mantém até 2.520 pregões por transação no Firestore da API, com origem por data. O BDI tem prioridade sobre a API opcional e o arquivo histórico. A rota de leitura não dispara a coleta do BDI. O cache de leitura dura cinco minutos por instância.
- O BDI fornece uma janela curta. Para completar períodos antigos, importe pelo painel administrativo o arquivo `investor-flow-5y` em JSONL ou JSONL.zip com saldos diários em R$ milhões (`date`, `foreign`, `institutional`, `individual`, `others`). Valem também os nomes documentados pelo Dados de Mercado. As janelas de 22, 252 e 1.260 pregões permanecem parciais até atingirem a cobertura necessária.
- Confira `latest`, `count`, `source` e `synced` na sincronização. HTTP 503 indica indisponibilidade, pausa ou série defasada. A consulta autenticada `GET /api/market/investor-flow?range=30d` retorna `referenceDate` para o último pregão e `updatedAt` para a atualização. Uma falha conserva a série anterior com `retained=true`.

## Fundamentos das posições

A API acompanha `users/{uid}/assets` no Firestore. A primeira leitura inclui as posições existentes. Alterações posteriores incluem compras, importações e restaurações. A API considera posições ativas do titular nas classes descritas em [Fontes de mercado](../arquitetura/fontes-de-mercado.md#indicadores-oficiais-e-estimativas-da-carteira). Uma posição encerrada sai da atualização automática, preservando o histórico compartilhado. A API reavalia a lista a cada 30 minutos enquanto a instância roda e reutiliza as leituras válidas por ticker.

- Cada sessão autenticada que acessa uma rota de carteira registra o próprio titular para monitoramento na instância. O registro em memória termina quando a instância encerra.
- Para iniciar sem acesso à carteira, configure `Market__OfficialOwners` com UIDs Firebase separados por vírgula. O deploy aceita o secret de repositório `MARKET_OFFICIAL_OWNERS`. Essa lista também define o escopo de descoberta de posições na sincronização oficial. Nenhum UID é enviado aos sites de mercado.
- O workflow `sync-portfolio-fundamentals.yml` chama `POST /api/v1/admin/market/sync-fundamentals` a cada seis horas e permite execução manual. Requer titulares configurados no servidor e identidade OIDC do workflow correspondente em `main`. Retorna as contagens `total` e `missing` (sem leitura recente da BRAPI nem do cálculo próprio). Sem escopo configurado, retorna 503. O agendamento cobre os períodos em que o Cloud Run suspende o processamento de fundo.

O que cada fonte entrega e como as leituras são conferidas está em [Fontes de mercado](../arquitetura/fontes-de-mercado.md).

Conferido em 2027-01-02.
