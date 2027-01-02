# Camadas

Para quem vai escrever ou revisar código da API. Ao fim, você sabe em que projeto cada código mora, o que ele pode referenciar e que teste acusa o desvio.

A regra de distribuição é a de [AGENTS.md](../../AGENTS.md). Esta página explica como ela é garantida.

```mermaid
flowchart LR
    Api --> Application
    Api -->|"só na composição"| Infrastructure
    Infrastructure --> Application
    Infrastructure --> Domain
    Application --> Domain
```

## O que mora em cada uma

| Projeto | O que tem | O que referencia |
|---|---|---|
| `CompreiNoTopo.Domain` | Entidades e regras financeiras puras. Data, série e moeda chegam por parâmetro | Nenhum projeto |
| `CompreiNoTopo.Application` | Casos de uso em `UseCases/`, portas em `Abstractions/`, DTOs e o catálogo de configurações | Domain |
| `CompreiNoTopo.Infrastructure` | Adaptadores das portas: Firestore, fontes de mercado, IA, avisos e os orquestradores das rotinas em `Jobs/` | Application e Domain |
| `CompreiNoTopo.Api` | Composição, autenticação e endpoints | Application e Infrastructure |

`Api` referencia `Infrastructure` porque é ela que registra os adaptadores. Essa liberdade vale para `Extensions/`, não para `Endpoints/`: o endpoint recebe a porta ou o caso de uso.

## Quem garante

| Verificação | O que lê | O que recusa |
|---|---|---|
| Os arquivos `.csproj` | Referências entre projetos | Um projeto de dentro enxergar um de fora: o build não compila |
| [`DomainBoundaryTests`](../../tests/CompreiNoTopo.Tests/Domain/DomainBoundaryTests.cs) | O código compilado (IL) de Domain | Ler o relógio ou o ambiente do processo, ou sair da camada, mesmo por apelido de tipo |
| [`ReleaseBoundaryTests`](../../tests/CompreiNoTopo.Tests/Application/ReleaseBoundaryTests.cs) | O IL de Application | Ler arquivo físico ou configuração do host |
| [`EndpointBoundaryTests`](../../tests/CompreiNoTopo.Tests/Application/EndpointBoundaryTests.cs) | Os handlers registrados e o que o compilador gera a partir deles | Um endpoint depender de tipo de Infrastructure |
| [`tools/architecture/check.cjs`](../../tools/architecture/check.cjs) | O texto do código e a composição | As regras abaixo |

`check.cjs` também recusa:

- SDK do Firestore no host fora de `ServiceCollectionExtensions.cs`;
- pacote de persistência, ASP.NET, variável de ambiente ou arquivo em Domain e Application;
- gravação no cache global sem tamanho declarado;
- `RunTransactionAsync` fora de `ContendedTransactions.cs`, que repete a disputa e traduz o erro;
- cliente HTTP sem a política de resiliência comum;
- captura do contrato alterada sem atualizar o hash revisado.

A lista de exceções (`tools/architecture/baseline.json`) está vazia e precisa continuar assim: o próprio verificador falha se ela tiver um item.

## Por que dois tipos de verificação

A busca no texto é rápida e dá o arquivo e o trecho. A leitura do compilado pega o que o texto esconde, como um apelido de `using` ou uma função anônima. Os testes de IL rodam em binário sem instrumentação de cobertura, porque a instrumentação acrescenta chamadas que não são do código.

## Para seguir

- Criar uma rota: [Criar um endpoint](../guias/novo-endpoint.md).
- Ligar uma fonte externa: [Ligar uma fonte de dados](../guias/nova-fonte-de-dados.md).
- O que cada endpoint recebe: [Dependências dos endpoints](dependencias-dos-endpoints.md).
- As portas da carteira: [Portas](portas.md).

Conferido em 2027-01-02.
