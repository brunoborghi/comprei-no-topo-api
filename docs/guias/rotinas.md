# Operar as rotinas

Para quem liga, desliga ou confere as coletas agendadas. Ao fim, você sabe que workflow chama cada coleta, como pausar uma fonte e o que olhar no resultado.

O desenho do executor, as reservas e a reversão estão em [Rotinas](../arquitetura/rotinas.md). As identidades de cada workflow estão em [Segurança](../arquitetura/seguranca.md).

## Fluxo de investidores da B3

O deploy deste projeto habilita a coleta autorizada do [Boletim Diário da B3](https://arquivos.b3.com.br/bdi/tabelas). Em outros ambientes, use `Market__BdiEnabled=true` somente com autorização da B3. Para desligar no Cloud Run, defina a variável de repositório `BDI_ENABLED=false` e publique novamente. A variável de repositório `DISABLED_MARKET_ADAPTERS=flow` pausa a coleta e mantém a leitura do histórico. Ela vale depois de publicar a API e o executor: ver [como desligar uma fonte](../arquitetura/rotinas.md#desligar-uma-fonte-de-mercado).

- `sync-investor-flow.yml` dispara após deploy bem-sucedido da main, às 21h35 de segunda a sexta e às 7h35 de terça a sábado (Brasília), além da execução manual. Usa a identidade OIDC exclusiva do workflow em `main` para `POST /api/v1/admin/market/sync-investor-flow`.
- A tabela `SharesInvesVolum` informa compras e vendas acumuladas no mês em milhares de reais. A data efetiva vem do texto da tabela, geralmente dois dias úteis antes do boletim. O saldo de cada pregão é a diferença dos saldos acumulados consecutivos dividida por mil. O primeiro pregão do mês parte de zero. Sem a base anterior, o dia é omitido. O campo `othersMn` inclui instituições financeiras e outros.
- O documento `market/shared/investorFlow/daily` mantém até 2.520 pregões por transação no Firestore da API, com origem por data. O BDI é a única fonte que coleta hoje. Um pregão antigo de outra origem só é trocado por uma leitura do BDI. A rota de leitura não dispara a coleta do BDI. O cache de leitura dura cinco minutos por instância.
- O BDI fornece uma janela curta. A importação pelo painel administrativo foi [encerrada na E03](../historico/e03.md) e responde 410. Períodos antigos entram pela carga histórica de [`tools/BdiHistory`](../../tools/BdiHistory/README.md), feita por um operador autorizado. As janelas de 22, 252 e 1.260 pregões permanecem parciais até atingirem a cobertura necessária.
- Confira `latest`, `count`, `source` e `synced` na sincronização. HTTP 503 indica indisponibilidade, pausa ou série defasada. A consulta autenticada `GET /api/market/investor-flow?range=30d` retorna `referenceDate` para o último pregão e `updatedAt` para a atualização. Uma falha conserva a série anterior com `retained=true`.

## Fundamentos das posições

A cada execução, a rotina lê as posições dos titulares configurados e atualiza os indicadores de cada ativo, nas classes descritas em [Fontes de mercado](../arquitetura/fontes-de-mercado.md#indicadores-oficiais-e-estimativas-da-carteira). Não há acompanhamento contínuo: uma compra, importação ou restauração entra na execução seguinte. Uma posição encerrada sai da atualização, e o histórico compartilhado fica. Uma leitura ainda válida é reaproveitada, e as consultas do app só leem o que está gravado.

- **Quem entra.** Configure `Market__OfficialOwners` com UIDs do Firebase separados por vírgula, de um a cem. O deploy aceita o secret de repositório `MARKET_OFFICIAL_OWNERS`. A mesma lista define de quem são as posições descobertas pela sincronização oficial. Nenhum UID vai para os sites de mercado.
- **Quando roda.** O workflow `sync-portfolio-fundamentals.yml` chama `POST /api/v1/admin/market/sync-fundamentals` a cada seis horas e aceita execução manual. Exige a identidade OIDC do próprio workflow em `main`.
- **O que conferir.** `total` conta as posições e `missing` as que ficaram sem leitura atual da BRAPI e do cálculo próprio. Sem titulares configurados, a resposta é 503.

## Alertas

`evaluate-alerts.yml` avalia os alertas ativos e envia os avisos. A agenda está desligada no arquivo, e o workflow só roda à mão até que os pré-requisitos de [brapi-acompanhamento](../../openspec/changes/brapi-acompanhamento/design.md) sejam cumpridos. Um disparo manual usa a API de verdade e pode enviar aviso às pessoas.

## Executor

As quatro rotinas chamam o executor privado indicado em `JOBS_BASE_URL`. O deploy da API **não** o atualiza: depois de uma mudança que afete as coletas, publique também o executor, conforme [Ensaio e corte](../arquitetura/rotinas.md#ensaio-e-corte-com-uma-agenda).

A lista de todos os workflows agendados está em [Rotinas agendadas](../referencia/rotinas-agendadas.md).

O que cada fonte entrega e como as leituras são conferidas está em [Fontes de mercado](../arquitetura/fontes-de-mercado.md).

Conferido em 2027-01-02.
