# Desenho: Medição de produto (API)

## D1. Porta e implementações

```text
src/CompreiNoTopo.Application/Abstractions/IProductEvents.cs     # porta
src/CompreiNoTopo.Application/Analytics/ProductEvent.cs          # nome + parâmetros + conta opcional
src/CompreiNoTopo.Application/Analytics/ProductEvents.cs         # uma fábrica por evento do catálogo
src/CompreiNoTopo.Infrastructure/Analytics/GaMeasurementSender.cs
src/CompreiNoTopo.Infrastructure/Analytics/NoProductEvents.cs    # não faz nada
src/CompreiNoTopo.Infrastructure/Analytics/AnalyticsConsent.cs   # lê a preferência da conta
```

```csharp
public interface IProductEvents
{
    /// Nunca lança. Volta em até 2 segundos, enviado ou não.
    Task SendAsync(ProductEvent productEvent, CancellationToken ct);
}
```

`ProductEvent` só é construído pelas fábricas de `ProductEvents` (`NoticeSent(...)`, `JobCompleted(...)`, `JobFailed(...)`), com parâmetros tipados. Não há construtor público com nome livre.

Registro na injeção: `GaMeasurementSender` quando `GA_MEASUREMENT_ID` e `GA_API_SECRET` estão presentes e não vazios; `NoProductEvents` em qualquer outro caso.

## D2. Envio

- `POST https://www.google-analytics.com/mp/collect?measurement_id=<id>&api_secret=<segredo>`, corpo JSON.
- Evento de conta: `client_id` = `srv.` mais os 16 primeiros caracteres hexadecimais do SHA-256 do identificador da conta; `user_id` = o identificador da conta, o mesmo que o app envia.
- Evento de rotina: `client_id` = `srv.jobs`; sem `user_id`.
- Sem `engagement_time_msec` e sem `session_id`: o evento não deve contar sessão nem usuário ativo.
- Um evento por chamada. Teto de 2 segundos, sem nova tentativa. Qualquer erro é engolido e registrado com o nome do evento e o tipo da exceção, nada mais.
- Cliente HTTP nomeado próprio, sem registro de requisição: a URL carrega o segredo. Nenhum registro da API pode conter `api_secret`.
- O formato do corpo e os nomes dos campos devem ser conferidos na documentação atual do Measurement Protocol do GA4 na tarefa 1.3, não copiados deste texto.

## D3. Catálogo

O catálogo é o do app (`openspec/contracts/analytics-events.json`). O gerador de lá escreve `tool/analytics/server-events.json`, só com os eventos de origem `server`. A API guarda uma cópia em `tests/CompreiNoTopo.Tests/server-events.json`, como faz com `contracts.runtime.json`.

Um teste percorre as fábricas de `ProductEvents` e confere, contra a cópia: o nome de cada evento, o conjunto exato de parâmetros e os valores dos que são lista fechada (`kind`, `result`, `job`). Evento novo no servidor começa pelo catálogo, no app.

| Evento | Conta | Parâmetros |
|---|---|---|
| `notice_sent` | Sim | `kind`: `price`, `income`; `ticker`; `result`: `sent`, `no_device`, `refused` |
| `server_job_completed` | Não | `job`; `duration_ms`; `result`: `ok`, `partial` |
| `server_job_failed` | Não | `job`; `failure` (tipo da exceção ou código de recusa da fonte); `duration_ms` |

`job` é a família da rotina, não a chave da reserva. A conferir contra o código na tarefa 1.1: `alerts_evaluate`, `sync_official`, `sync_fundamentals`, `sync_investor_flow`, `portfolio_fundamentals`, `portfolio_maintenance`, `wealth_backfill`.

## D4. Onde cada evento nasce

- **Rotinas.** O evento sai uma vez por execução da rotina, no ponto de entrada dela (o método que a rota ou o agendamento chama), não por reserva. Conferido em 01/01/2027: `JobReservations.RunAsync` é chamado com chaves finas, uma por tabela (`table/<página>`), por lote (`fundamentals/brapi/<resumo>`), por carteira (`history/<conta>`) e por identidade de ativo. Medir por reserva geraria dezenas de eventos por rotina e poria identificador de conta no nome. Regras: reserva perdida em todas as partes e execução de ensaio (`Rehearsal`) não enviam; `result` é `partial` quando alguma parte volta incompleta ou fica sem reserva, `ok` quando todas concluem; rotinas que rodam por carteira (`history/<conta>`, manutenção) enviam um evento por rodada, sem a conta.
- **Avisos.** Em `AlertsWorker.FireAsync`, depois de gravar o aviso e tentar o envio: `sent` quando pelo menos um aparelho recebeu, `no_device` quando a conta não tem aparelho registrado, `refused` quando todos os envios foram recusados. Um evento por aviso gravado. Ensaio não envia.

## D5. Preferência da conta

`AnalyticsConsent` lê `analyticsEnabled` do perfil (`users/{conta}`) no banco nomeado. Ausente vale ligado, como no app. Desligado: o evento de conta não é enviado. Falha na leitura: não envia. Guarda em memória por 10 minutos, por conta. Evento de rotina não consulta nada.

## D6. O que nunca sai

Título e corpo do aviso, valor, quantidade, preço, e-mail, nome, mensagem de exceção, URL de fonte. `ticker` pode sair (decisão D3 do titular, no app). `failure` é o nome do tipo ou um código de lista fechada.

## D7. Configuração

| Nome | Onde | Segredo |
|---|---|---|
| `GA_MEASUREMENT_ID` | Variável do serviço no Cloud Run | Não |
| `GA_API_SECRET` | Secret Manager, montado como variável | Sim |

Sem os dois, a API não envia. Nenhum valor desses entra em arquivo versionado: o repositório é público.
