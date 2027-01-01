# Proposta: Medição de produto (API)

A medição do app está na mudança de mesmo nome em `comprei-no-topo-app`, onde ficam o catálogo de eventos, as decisões do titular e o painel. Esta parte cobre os eventos que só o servidor conhece.

## Por quê

O app passa a enviar ao Google Analytics 4 o que a pessoa faz nele. Parte do produto, porém, acontece sem o app aberto: a API avalia alertas e envia avisos, e roda rotinas de coleta e de manutenção. Sem esses eventos, o painel mostra que alguém abriu um aviso, mas não quantos avisos saíram; e não mostra se uma rotina que alimenta a tela falhou naquele dia.

O titular decidiu (T9, em `decisoes.md` do app) que esses eventos entram no mesmo GA, neste plano.

## O que muda

1. **Envio pelo Measurement Protocol do GA4**, num fluxo próprio ("Servidor") da mesma propriedade do app.
2. **Três eventos**, definidos no catálogo do app (`openspec/contracts/analytics-events.json`, origem `server`):
   - `notice_sent`: um aviso gravado para uma conta e o resultado do envio ao aparelho.
   - `server_job_completed` e `server_job_failed`: o fim de cada rotina, com a duração.
3. **Preferência da conta respeitada**: evento ligado a uma conta só sai se a medição estiver ligada no perfil dela.
4. **Desligado sem configuração**: sem o identificador do fluxo e o segredo no ambiente, nada é enviado. Desenvolvimento, testes e CI não enviam.

## O que não muda

- Nenhuma rota, nenhum contrato HTTP, nenhum cálculo.
- Nenhuma rotina passa a depender do envio: falha ou demora do GA não altera o resultado nem o tempo de resposta além de um teto curto.
- Os registros de operação da API continuam sendo a fonte para diagnóstico. O GA recebe contagem e duração, não detalhe.
- Título, corpo do aviso, valores, quantidades e e-mail nunca são enviados.
- Custo zero: o Measurement Protocol não tem cobrança.

## Medição

Esta mudança é a própria medição. Eventos: `notice_sent`, `server_job_completed`, `server_job_failed`.

## Dependências

- Onda 1 da mudança `medicao-de-produto` do app na `main` dela: o catálogo e o arquivo `tool/analytics/server-events.json`.
- Onda 0 do app (titular): o fluxo "Servidor" criado no GA4 e a chave do Measurement Protocol.

## Riscos

- **Segredo na URL.** O Measurement Protocol recebe a chave na query. O cliente HTTP desse envio não registra a URL, e um teste confere.
- **Rotina virar usuário ativo no GA.** O evento não leva tempo de engajamento nem sessão. Conferência no GA depois do deploy (tarefa 2.2).
- **Evento recusado em silêncio.** O endpoint de produção responde 2xx mesmo para corpo inválido. A tarefa 2.2 valida o corpo no endpoint de depuração.
- **Rotina encerrada antes do envio.** O envio é aguardado dentro da rotina, com teto de 2 segundos, não deixado em segundo plano.

## Fora de escopo

- Conteúdo de IA gerado no servidor (carta da semana, balanço): os eventos entram pela mudança `jornada-de-ia`, na onda que cria cada conteúdo (tarefa 2.3).
- Medição de rotas HTTP, latência e erro por rota: isso é operação, fica nos registros.
