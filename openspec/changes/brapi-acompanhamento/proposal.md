# Proposta: Acompanhamento pela BRAPI (API)

## Por quê

A BRAPI Pro traz leituras que a plataforma não tem ou tem de fonte frágil:

- As notícias vêm de RSS do Google e do Yahoo, sem tipo de evento nem relevância, e sem ligação confiável com o ativo.
- As datas de balanço vêm de um módulo do Yahoo, sem dizer se a data é confirmada.
- O alerta de preço só dispara com o app aberto, e só para ativos que estejam na carteira ou na faixa de referência.
- `YieldCurves` de `/api/market/macro` chega vazio.
- Não há leitura de administradores, acionistas nem opções.

O estudo está em `openspec/changes/brapi-fonte-principal/estudo.md`.

## O que muda

- **Notícias.** A BRAPI vira a primeira fonte de notícias de ativos da B3, com tipo de evento, sentimento, relevância de 1 a 5 e as fontes citadas. O feed atual vira reserva.
- **Agenda.** Datas de resultado pela BRAPI, com estado (agendado, publicado, atrasado) e se a data é confirmada ou estimada. Subscrições entram na agenda.
- **Administradores e acionistas.** Rota nova `/ownership/{ticker}`.
- **Alertas no servidor.** Um job avalia as regras com as cotações já coletadas, grava o aviso e envia push.
- **Opções.** Rotas novas `/options/{ticker}` e `/options/{ticker}/chain`, com volatilidade implícita e gregas, de fim de dia.
- **Curva de juros.** `YieldCurves` passa a ser preenchida pelos futuros de DI e de cupom de IPCA.

## O que não muda

- O alerta continua guardado em `users/{uid}/priceAlerts`, escrito pelo app.
- O briefing e a análise por IA continuam no Gemini.
- Copom, Fed e os demais itens da agenda.
- Nenhuma ordem, recomendação ou sinal de compra e venda. Opções são leitura, não estratégia.

## Dependências

- `brapi-fonte-principal` Onda 0 e 1A (cotações em lote) publicadas.
- `brapi-fundamentos` Onda 0 publicada: esta mudança mexe nos mesmos arquivos de contrato e de registro, depois dela.
- App: mudança de mesmo nome.
- Do titular, antes da Onda 3: permissão de envio de mensagens (FCM) para a conta de serviço do executor e os demais itens da Onda 3 em `design.md`. O iOS fica fora por decisão de 31/12/2026, então a chave APNs da Apple não é pré-requisito.

## Riscos

- **Texto gerado por IA.** Títulos e resumos da BRAPI são escritos por IA a partir de fontes citadas, e a documentação não traz termos de redistribuição. A API repassa título, resumo, pontos e fontes, marca o item como gerado e não repassa o artigo inteiro.
- **Atraso do alerta.** O dado tem 15 minutos de atraso e o job roda a cada 5. O aviso diz a hora do preço. Não serve para execução de ordem, e o texto não sugere isso.
- **Agendador.** O cron do GitHub Actions pode atrasar mais de 10 minutos. Se o atraso medido passar de 15 minutos em uma semana, a troca por Cloud Scheduler entra como tarefa.
- **Opções só de fim de dia.** Os dados chegam por volta das 21h. Toda leitura leva a data do pregão.
- **Cota.** Notícias e opções são da classe `detail`, a primeira a parar com a cota do mês abaixo de 10%.
