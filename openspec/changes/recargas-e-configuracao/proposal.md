# Proposta: Recargas e configuração pela plataforma (API)

## Por quê

A BRAPI Pro é a fonte da B3 desde 30/12/2026 e cada requisição conta na cota de 500.000 por mês. O levantamento de 31/12/2026 (`levantamento.md`) mostrou que a API pede mais do que o dado muda e que nenhum tempo, teto ou chave pode ser alterado sem nova revisão no Cloud Run.

Estado de hoje:

- A cotação da B3 fica guardada 120 s com o pregão aberto. A BRAPI muda o preço a cada 5 minutos.
- A guarda é por instância e sem trava: dois pedidos simultâneos pagam duas vezes.
- `/quotes` fatia o pedido em 35 e a BRAPI aceita 20. Cada fatia vira duas requisições.
- O histórico diário usa os mesmos 120 s da cotação.
- O pregão é segunda a sexta, 10h às 18h, sem feriado. O app usa 10h às 17h.
- Todos os prazos são constantes no código. Tetos da BRAPI, chaves liga/desliga e modelos de IA são variáveis de ambiente. A lista de acesso é lida na partida.
- O leitor de `system/config` existe e não tem chamador.
- O contador de uso da BRAPI zera a cada dia e não guarda histórico. Não há contagem de uso da IA.

## Decisões do titular (31/12/2026)

1. Cotação da B3 no pregão alinhada aos 5 minutos da fonte: a API guarda 5 minutos e o app pede a cada 60 s.
2. Fora do pregão, parar por classe de ativo: B3 e EUA têm uma leitura ao abrir a tela e nada mais até a abertura. Cripto e câmbio continuam. Feriados passam a contar.
3. Editáveis pela tela de administração: tempos e tetos da BRAPI, chaves liga/desliga e manutenção, IA e listas de conteúdo, acesso e parâmetros financeiros.
4. Painel de consumo com 90 dias de histórico por dia e por classe de uso.

## O que muda

- **Configuração da plataforma.** Um catálogo fechado de chaves, com tipo, padrão, mínimo e máximo, guardado em `system/config` e lido pela API a cada 60 s. Rotas para o app ler a parte dele e para o administrador ler, alterar e ver o histórico.
- **Cotações.** Guarda por ticker, com vencimento alinhado à janela de 5 minutos, pedidos simultâneos compartilhados e lote único de 20.
- **Histórico diário.** Guardado até a próxima abertura do pregão.
- **Pregão.** Estado de cada mercado (B3, EUA, câmbio, cripto) calculado na API, com feriados, e entregue ao app.
- **Orçamento.** Tetos, lote e concorrência da BRAPI lidos da configuração.
- **Consumo.** Histórico diário da BRAPI por classe e contagem de uso da IA.
- **Chaves.** Manutenção, pausas e desligamentos lidos da configuração.
- **IA e listas.** Modelos, limites de entrada, ativos de descoberta e consultas de notícias.
- **Acesso.** Lista de e-mails liberados e de administradores editável, somada à do deploy.
- **Financeiros.** CDI e IPCA de reserva com um valor só.

## O que não muda

- Segredos (`BRAPI_TOKEN`, `GEMINI_API_KEY`, `OAUTH_JWT_SECRET`) continuam no Secret Manager.
- Prompts e schemas da IA continuam no código, versionados.
- Regras fiscais (alíquotas, isenção, DARF mínimo) e definições de risco continuam no código.
- As chaves de migração e segurança continuam só no deploy: `FreezeForMigration`, `RequireVersionedCommands`, `ResetEnabled`, `ApprovedRetentionDays`, `Disable*Cache`, `Security:ScalarEnabled`, `Jobs:Role`, `Market:PauseOfficialPublication`.
- As variáveis de ambiente atuais continuam valendo como padrão quando a plataforma não tem valor.
- Ordem das fontes e regra dos 30 minutos para `Operational`.

## Dependências

- A mudança do app de mesmo nome consome as rotas. A Onda 0 do app vem depois da Onda 0 daqui.
- `brapi-fonte-principal` D2.4 (calendário de pregão da BRAPI): quando publicado, vira a fonte de feriado da B3 nesta mudança. Até lá vale `FixedIncomeYieldEngine.IsBusinessDay` mais as datas extras da configuração.
- `brapi-fonte-principal` D2.1 (fechamento diário guardado) reduz ainda mais o histórico. Esta mudança não depende dele.
- `brapi-fonte-principal` 1B (proventos v2 em lote) segue lá.

## Riscos

- **Valor errado na tela derruba a cota ou tranca o acesso.** Cada chave tem mínimo e máximo no código. O administrador do deploy vale sempre. `CONFIG_SOURCE=env` no Cloud Run ignora a plataforma sem deploy de código.
- **Firestore fora do ar.** A API segue com o último valor lido. Na partida sem leitura, usa variável de ambiente e padrão.
- **Várias instâncias.** Cada uma lê em até 60 s. Uma alteração leva até 60 s para valer em todas.
- **Preço até 5 minutos mais velho.** É o ritmo da fonte. A resposta continua trazendo a hora do preço.
- **CDI de reserva.** O valor único (12,15%) muda o cálculo de quem hoje cai nos 11,25% do app. A Onda 1E mede quantos caminhos usam a reserva antes de trocar.
