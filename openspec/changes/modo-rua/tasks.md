# Tarefas: Modo rua (API)

Ler `proposal.md` e `design.md` desta pasta antes de começar, e `design.md` da mudança de mesmo nome em `comprei-no-topo-app` para as decisões do responsável. As tarefas 0.x a 3.x de lá são do app. Nenhum nome de rede, ticker, saldo ou valor do titular entra em arquivo versionado, teste ou log.

Aceite comum da API: o bloco "Validação" de `design.md`.

## 1. Onda 1 · Regras do banco

Não depende do app. A Onda 1 do app depende da tarefa 1.3.

- [x] 1.1 Testes em `tools/firestore/rules.test.cjs` e D1: `safety/street`. Dono lê e grava; outro titular não; `docId` diferente de `street` negado; campo a mais negado; `salt` fora do formato negado; `salt` trocado na atualização negado; pedido sem `pendingAt` negado; `pendingAt` diferente da hora do servidor negado; pedido mantido com o mesmo `pendingAt` aceito; `delete` e `list` negados; gravação sem perfil negada.
- [x] 1.2 Testes e D1: `trustedNetworks`. Dono cria, lê, lista com limite de até 10, atualiza e apaga; outro titular não; `points` vazio ou com 13 itens negado; `label` vazio ou com 41 caracteres negado; `createdAt` trocado na atualização negado; lista sem limite negada.
- [x] 1.3 Regras em `tools/firestore/named.rules`, publicadas no banco nomeado. Conferir que a regra do perfil não foi tocada.
  - Publicadas pelo titular em 02/01/2027, a partir do commit `c1fad84d` (merge do PR 167). A regra do perfil não mudou. Maior gravação do perfil: cerca de 985 de 1000 expressões antes e depois. As coleções novas usam até cerca de 340.
- [x] 1.4 Avisar na mudança do app que as regras estão publicadas, com o commit. O contrato do Firestore é atualizado lá (tarefa 1.2 do app), com os campos de D1.
- [x] 1.5 Aceite comum da API.

## 2. Onda 2 · Push e widget

Depende da Onda 1. As tarefas 2.1 e 2.3 podem rodar em paralelo depois de 2.0: não têm arquivo em comum além da interface.

- [x] 2.0 D3: `IStreetModeReader` em `Application/Abstractions` e a implementação sobre o Firestore nomeado, com o cache de 5 minutos. Testes: documento ausente, `ownerId` de outro titular, `enabled` verdadeiro e falso, falha de leitura (não lido: push genérico, `503` no widget).
- [x] 2.1 Testes e D2: textos genéricos em `AlertRules`; `AlertsWorker` envia o genérico e sem `ticker` quando o modo está ligado, e o texto completo quando desligado. O documento de `notices` é igual nos dois casos.
- [x] 2.2 Teste de `PushSender.Payload`: sem `ticker` em `data` quando a mensagem não o traz.
- [x] 2.3 Testes e D3: `QueryPortfolioWidget` e a rota. Modo ligado devolve só `locked` e `asOf`, sem ler a carteira; modo desligado devolve `locked: false` e o retrato de antes; `ETag` e `304` nos dois estados.
- [x] 2.4 Captura da API e `openapi.yaml` no app com o campo `locked`.
  - [x] Captura da API: só o campo `locked` em `PortfolioWidgetView`.
  - [x] `openapi.yaml` e captura no app (PR 235 de lá, 02/01/2027). A resposta bloqueada não está na captura, que descreve um corpo por status: no `openapi.yaml`, o `200` vira `oneOf` dos dois corpos.
- [x] 2.5 Aceite comum da API.
- [ ] 2.6 Depois de publicado, com o responsável: ligar o modo, disparar um alerta de teste e conferir o texto na tela bloqueada do celular e no navegador; conferir o widget depois de uma atualização em segundo plano. Desligar e conferir a volta.

## 3. Onda 3 · Nome dos pontos de acesso

Decisão do responsável em 02/01/2027 (V-04 do design do app): a aba Segurança lista os pontos de cada rede, e cada ponto pode ter um nome. Só regras e testes: nenhum C# muda. A frente 3B do app só é mesclada depois de 3.3.

- [x] 3.1 Testes em `tools/firestore/rules.test.cjs` e D1: `pointLabels` em `trustedNetworks`. Documento sem o campo aceito, na criação e na atualização; mapa com nomes de pontos presentes aceito; chave que não está em `points` negada; 13 entradas negadas; valor que não é mapa negado; outro campo a mais continua negado; remover um ponto e o nome dele na mesma gravação aceito. Os hashes e os nomes dos testes são sintéticos.
- [x] 3.2 Regra em `tools/firestore/named.rules`: `hasOnly` passa a aceitar `pointLabels`, e `hasAll` continua com os seis campos. Medir as expressões de `trustedNetworks` no emulador, com 12 pontos e 12 nomes, e conferir que a regra do perfil não foi tocada. Total exigido em `verify-integration.ps1` atualizado. `docs/arquitetura/seguranca.md` com uma frase sobre o campo.
  - Medido em 02/01/2027, com 12 pontos e 12 nomes de 40 caracteres: até cerca de 271 de 1000 expressões. Sem o campo, a mesma gravação foi de cerca de 244 para 250. A regra do perfil não mudou: cerca de 985 antes e depois.
- [x] 3.3 Publicação pelo responsável, com os mesmos passos da Onda 1 (`docs/arquitetura/seguranca.md`, seção 3). Registrar aqui a data e o commit, e avisar na mudança do app.
  - Publicadas pelo titular em 02/01/2027, a partir do commit `b35d9794` (merge do PR 179). O app foi avisado pela sessão que coordena a mudança.
- [x] 3.4 Aceite comum da API.
