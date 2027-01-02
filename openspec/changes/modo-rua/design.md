# Design: Modo rua (API)

As decisões do responsável (P-01 a P-15) e as decisões técnicas que ele confirmou em 01/01/2027 (T-01 a T-08) estão em `design.md` da mudança do app. As que tocam a API: P-05 (chave e redes na conta), P-07 (push genérico), P-06 e T-05 (widget bloqueado também pela rota).

## D1. Regras do banco nomeado

Arquivo: `tools/firestore/named.rules`. Testes: `tools/firestore/rules.test.cjs`. O bloco de `devices` (`isValidDevice` e `match /devices/{deviceId}`) é o modelo: dono, lista fechada de campos, hora do servidor.

### `/users/{userId}/safety/{docId}`

Só o documento `street` existe. Qualquer outro `docId` é negado.

| Campo | Regra |
|---|---|
| `ownerId` | Igual a `request.auth.uid` e a `userId` |
| `enabled` | `bool` |
| `salt` | String de 32 caracteres, `^[0-9a-f]{32}$`. Na atualização, igual ao existente |
| `pendingKind` | Ausente, ou `disable`, ou `network` |
| `pendingNameHash`, `pendingPointHash` | Só com `pendingKind == 'network'`: `^[0-9a-f]{64}$` |
| `pendingLabel` | Só com `network`: string de 1 a 40 caracteres |
| `pendingNetworkId` | Só com `network`, opcional: passa em `isValidId` |
| `pendingAt` | Presente se e só se `pendingKind` está presente. Ao criar ou trocar o pedido, igual a `request.time`; mantido igual quando o pedido não muda |
| `updatedAt` | Igual a `request.time` |

- `hasOnly` com esses dez campos; `hasAll` com `ownerId`, `enabled`, `salt`, `updatedAt`.
- Com `network`, `pendingNameHash`, `pendingPointHash` e `pendingLabel` são obrigatórios. Campo ausente quer dizer sem a chave: `null` é recusado.
- Gravar `pendingAt` com a hora do servidor é aceito também quando o conteúdo do pedido é o mesmo: é um pedido novo, e a contagem recomeça. As regras não o distinguem de um pedido trocado.
- `get`: dono. `list`: negado. `create` e `update`: dono, documento válido, e o perfil `/users/{userId}` existe depois da gravação (`existsAfter`, como em `devices`). `delete`: negado, para o sal não se perder.

### `/users/{userId}/trustedNetworks/{networkId}`

| Campo | Regra |
|---|---|
| `ownerId` | Igual a `request.auth.uid` e a `userId` |
| `label` | String de 1 a 40 caracteres |
| `nameHash` | `^[0-9a-f]{64}$` |
| `points` | Lista de 1 a 12 itens. As regras não percorrem listas: o tamanho é validado, e o formato de cada item é do app |
| `createdAt` | Igual a `request.time` na criação; igual ao existente na atualização |
| `updatedAt` | Igual a `request.time` |
| `pointLabels` | Onda 3. Opcional. Mapa de até 12 entradas, e toda chave está em `points`. O tamanho de cada nome, de 1 a 40 caracteres, é do app: as regras não percorrem mapas |

- `hasAll` com os seis campos obrigatórios. `hasOnly` com os seis e, desde a Onda 3, `pointLabels`.
- `pointLabels`, quando presente: `data.pointLabels is map`, `data.pointLabels.size() <= 12` e `data.pointLabels.keys().hasOnly(data.points)`. Documento sem o campo continua válido, para as redes já gravadas.
- `get`: dono. `list`: dono, com `request.query.limit <= 10`. `create`, `update`, `delete`: dono e documento válido.
- O limite de 10 redes é do app: as regras não contam documentos.

### O que as regras não fazem

- Não impõem a espera de 1 hora: não sabem se o aparelho está em rede segura. `pendingAt == request.time` só garante que a contagem parte da hora do servidor.
- Não impedem `enabled: false` direto. Quem tem o token grava.

Isso é coerente com P-01 e fica registrado em "Limites" no design do app.

### Contrato

`openspec/contracts/firestore-contract.json` mora no app e é editado lá (tarefa 1.2 do app), com os campos desta seção. Não há captura do contrato do Firestore deste lado: a fonte é `named.rules`.

## D2. Push genérico

Hoje: `AlertsWorker` monta o aviso com `AlertRules.Title`, `Body`, `IncomeTitle` e `IncomeBody`, grava em `notices` e chama `IPushSender.SendAsync(new(notice.Title, notice.Body, alert.Id, alert.Ticker, notice.Id), tokens, ct)`. `PushSender.Payload` põe título e corpo em `notification` e `alertId`, `ticker` e `noticeId` em `data`.

Desenho:

1. `NamedAlertStore` ganha `StreetModeAsync(owner, ct)`: lê `/users/{owner}/safety/street` e devolve `enabled` quando o documento existe e `ownerId` confere; `false` caso contrário. Cache de memória de 5 minutos por titular (`IMemoryCache`, que o `AlertsWorker` já recebe).
2. `AlertRules` ganha os textos genéricos, em domínio puro:

   | Caso | Título | Corpo |
   |---|---|---|
   | Alerta de preço, variação ou indicador | "Um alerta seu disparou" | "Abra o app para ver." |
   | Provento anunciado | "Há provento novo" | "Abra o app para ver." |

3. No envio, com o modo ligado, a `PushMessage` leva o título e o corpo genéricos e **não leva `ticker`** em `data`. `alertId` e `noticeId` continuam: o app abre o aviso por eles depois do desbloqueio.
4. O documento em `notices` não muda: título e corpo completos, lidos só com o app aberto.
5. Falha ao ler `safety/street` conta como modo ligado no push: na dúvida, texto genérico. Na rota do widget, não (D3).
6. Nem o texto nem o estado do modo vão para o log, como já vale para o push.

## D3. Rota do widget

`GET /api/v1/portfolio/widget`, em `PortfolioEndpoints.cs`, caso de uso `QueryPortfolioWidget`.

Com o modo ligado para o titular, a resposta é `200` com:

```json
{ "locked": true, "asOf": "2027-01-01T12:00:00Z" }
```

- Sem `day`, `week`, `wealth`, `movers`, `income` nem `cards`. A carteira não é lida.
- `ETag` próprio para o estado bloqueado; `Cache-Control` como o da rota.
- Com o modo desligado, a resposta ganha `"locked": false` e o resto não muda. É acréscimo: o widget de hoje ignora o campo.
- A leitura do modo usa a mesma consulta de D2, por uma interface em `Application/Abstractions` (`IStreetModeReader`), implementada em `Infrastructure/Persistence/Firestore`.
- Falha ao ler o modo responde `503`, sem ler a carteira, sem `ETag` e com `no-store`. Não responde `locked: true`.

**Decisão do titular em 02/01/2027.** Antes, a falha contava como ligado também aqui. O widget do Android, ao receber `locked: true`, grava o bloqueio e só volta a chamar a rota quando o app é aberto: uma falha passageira travaria o widget de quem nunca ligou o modo. Com o `503`, ele mantém o que tem e tenta de novo. O widget que já está bloqueado no aparelho não consulta a rota e continua bloqueado. `IStreetModeReader` devolve ligado, desligado ou não lido, e cada consumidor decide.

## Validação

`dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, `node tools/architecture/check.cjs`, build Release sem avisos, testes unitários 100% verdes sem alterar expectativa existente, e os testes de regras de `tools/firestore` com o emulador.
