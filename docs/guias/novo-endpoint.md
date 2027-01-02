# Criar um endpoint

Para quem vai abrir uma rota nova na API. Ao fim, você tem a rota classificada, testada e ligada a um caso de uso, sem consulta ao banco nem cálculo no endpoint.

O exemplo cria `GET /api/v1/market/exemplo/{ticker}`, uma consulta fictícia. Ele segue o desenho de rotas que já existem, como [`OwnershipEndpoints`](../../src/CompreiNoTopo.Api/Endpoints/Market/OwnershipEndpoints.cs).

## Pré-requisitos

- A API compila na sua máquina. Ver [Primeiro dia](../comecar/primeiro-dia.md).
- A mudança está aberta em `openspec/changes/<nome>/`, aqui e no app, com a rota descrita. Ver [Entregar uma mudança](entregar.md).
- Você sabe em que projeto cada parte mora. Ver [Camadas](../arquitetura/camadas.md).

## Passos

```mermaid
flowchart LR
    endpoint["Endpoint, em Api"] --> caso["Caso de uso, em Application"]
    caso --> porta["Porta, em Application"]
    adaptador["Adaptador, em Infrastructure"] -->|"implementa"| porta
```

1. **Escreva o teste de aceitação.** Ele chama a rota e confere status e corpo, com a porta simulada. Inclua os casos negativos: sem sessão, conta de outra pessoa, escopo errado e fonte fora do ar.

2. **Defina a porta** em `src/CompreiNoTopo.Application/Abstractions/`. Ela devolve um tipo da própria camada e diz como avisa a ausência de dado:

   ```csharp
   public interface IExemploReader
   {
       // Não lança quando a fonte não responde: a leitura vem com o motivo.
       Task<SourceReading<ExemploReading>> ReadAsync(string ticker, CancellationToken ct);
   }
   ```

3. **Escreva o caso de uso** em `UseCases/<área>/` se houver regra, combinação de portas ou cálculo. Cálculo financeiro puro vai para Domain. Uma leitura que só repassa o que a porta devolve pode ir direto do endpoint à porta.

4. **Implemente o adaptador** em Infrastructure. Consulta, paginação, cache e tradução de erro ficam nele. Se ele chama um site novo, siga [Ligar uma fonte de dados](nova-fonte-de-dados.md).

5. **Registre** o adaptador em `src/CompreiNoTopo.Api/Extensions/ServiceCollectionExtensions.cs`. É o único lugar do host que conhece Infrastructure e Firestore.

6. **Mapeie a rota** em `src/CompreiNoTopo.Api/Endpoints/`. O endpoint valida a entrada, chama e traduz o resultado:

   ```csharp
   group.MapGet("/exemplo/{ticker}", async (string ticker, IExemploReader reader, CancellationToken ct) =>
   {
       var clean = ReadingResults.CleanTicker(ticker);
       if (!MarketSymbols.IsValidB3Ticker(clean)) return Results.BadRequest(new { error = "Ticker B3 inválido." });
       return (await reader.ReadAsync(clean, ct)).ToResult($"Exemplo de {clean} indisponível.");
   }).Produces<ExemploReading>().Produces(StatusCodes.Status400BadRequest)
     .Produces<ReadingUnavailable>(StatusCodes.Status404NotFound);
   ```

   As rotas de mercado usam o grupo `MarketReadings`, que já traz a política, o limite de requisições e o alias sem `v1`. Um arquivo novo de endpoints é chamado em `Program.cs`.

7. **Classifique cada método e alias** em [`access.csv`](../../src/CompreiNoTopo.Api/Security/access.csv). As colunas estão em [Matriz de acesso](../referencia/matriz-de-acesso.md).

8. **Atualize o contrato** nos dois repositórios. Siga [Atualizar um contrato](../referencia/contratos.md#atualizar-um-contrato): gere a captura em arquivo separado e revise a diferença antes de aceitá-la.

## Se a rota grava

- Tire o titular do token. Nunca do corpo.
- Exija `Idempotency-Key` e `X-Expected-Revision`, e grave a alteração, a revisão e o recibo na mesma transação. Ver [Dados](../arquitetura/dados.md#escrita-com-revisão-e-recibo).
- Busque os dados externos antes de abrir a transação.
- Use `RunContendedAsync`. O verificador recusa `RunTransactionAsync` direto.
- Teste a repetição da chave, a chave com outra carga, a revisão vencida e a resposta perdida.
- Uma operação que tira a carteira inteira ou troca muitas linhas é `current` na matriz.

## Se a rota lê o Firestore

Anote na proposta a frequência, as páginas, os índices, a quantidade de documentos e os bytes. Consulta sem limite não passa na revisão.

## Como conferir

```bash
node tools/architecture/check.cjs
dotnet test CompreiNoTopo.sln -c Release --filter 'Category!=Integration'
```

- `AccessTests` passa: a rota está na matriz, com a política certa, e recusa quem não deve entrar.
- `EndpointBoundaryTests` passa: o endpoint não depende de Infrastructure.
- A rota aparece em `http://localhost:5080/scalar`. O alias não aparece, de propósito.

Conferido em 2027-01-02.
