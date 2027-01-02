# E07 · Consolidação e dependências dos endpoints

**Aceite integrado local em 27/12/2026.** As nove áreas do Flutter e a API foram verificadas com a [adoção reversível da E06](leituras-da-carteira.md#adoção-e-reversão-por-titular). A suíte Layout confere o formato físico por titular. Autorização e contrato HTTP foram preservados. A publicação e a conversão de titulares reais continuam fora deste aceite.

## Tempo e opções do host

## Regra para novas entregas

O [motor](../../src/CompreiNoTopo.Domain/Services/PortfolioConsolidationEngine.cs) recebe `ConsolidationTime` com o instante técnico e o dia civil de São Paulo. A [aplicação](../../src/CompreiNoTopo.Application/UseCases/Portfolio/PortfolioUseCases.cs) captura o instante com `TimeProvider` e reutiliza o valor em posições e resumo. As consultas de mercado preservam seus cortes próprios. Um dia informado explicitamente ou pelo contexto de mercado mantém precedência sobre o dia de referência. O horário de resposta depois de uma exclusão continua separado do instante de cálculo.

As leituras com recomposição, inclusão, exclusão, importação simples e [por lotes](../../src/CompreiNoTopo.Application/UseCases/Portfolio/ImportBatchUseCase.cs), reconciliação e avaliação usam o mesmo mecanismo. Os testes de domínio recebem referência fixa. Não introduzir leituras de relógio do sistema ou variáveis de processo em Domain.

A [composição](../../src/CompreiNoTopo.Api/Configuration/PortfolioReportOptions.cs) resolve `CNT_DISABLE_RISK`, `CNT_DISABLE_FIRE` e `CNT_RISK_INPUTS` por instância de host. O valor literal `1` desativa cada relatório de modo independente. Uma referência de risco inválida gera aviso sem expor o conteúdo. A configuração é lida por instância e uma troca de configuração exige nova instância. Não há estado estático de configuração compartilhado entre hosts.

## Como conferir

Seguir [os comandos de validação](../referencia/contratos.md) e executar `node tools/architecture/check.cjs`. O [teste dos símbolos](../../tests/CompreiNoTopo.Tests/Domain/DomainBoundaryTests.cs) lê os metadados do binário Release. A regra de dependências do projeto e a comparação com a referência continuam ativas. O teste detectou os acessos antigos a relógio e ambiente mesmo sem depender da grafia no fonte. O binário dos testes serve de controle negativo.

- [Meia-noite em São Paulo](../../tests/CompreiNoTopo.Tests/Application/PortfolioUseCasesTests.cs) verifica que o relógio avança apenas uma vez e que UTC e o dia civil podem ter datas diferentes.
- [Risco, FIRE e comparação](../../tests/CompreiNoTopo.Tests/Infrastructure/ManagementComparisonHttpTests.cs) verificam as quatro combinações dos controles, as duas revisões, acesso anônimo recusado e preservação do livro.
- Conferir os resultados locais da [carga pareada](leituras-da-carteira.md), captura das consultas e integrações Flutter. Não repetir o ensaio cobrado para uma alteração que mantém as consultas.

## Fontes financeiras da carteira

A [composição](../../src/CompreiNoTopo.Api/Extensions/ServiceCollectionExtensions.cs) registra uma fonte e um catálogo por host. O [adaptador de arquivos](../../src/CompreiNoTopo.Infrastructure/Market/FilePortfolioReleaseSource.cs) resolve a configuração e abre os artefatos. A [porta e o catálogo](../../src/CompreiNoTopo.Application/UseCases/Portfolio/PortfolioReleases.cs) recebem versões, bytes ou um fluxo. Nenhum caso de uso monta caminhos ou escolhe um arquivo a partir da requisição.

| Fonte | Seleção por configuração | Verificação no consumo |
|---|---|---|
| Proventos e instrumentos | `DIVIDEND_ARCHIVE_SHA256`, `INSTRUMENT_ARCHIVE_SHA256` | Conteúdo, vínculo entre as versões e compatibilidade da carteira com a base de proventos |
| Fechamentos, meses e eventos | `RETURN_PRICE_SHA256`, `RETURN_MONTH_SHA256`, `RETURN_EQUITY_SHA256` | Versões de origem, datas de corte aplicáveis e registros |
| Preços diários | `DAILY_BRL_SHA256` | Leitura sequencial do CSV e verificação do conteúdo |
| Histórico privado | `TWR_PRIVATE_SHA256` | Montagem absoluta própria, integridade, titular e dados de origem |

A pasta compartilhada continua sendo `DIVIDEND_ARCHIVE_DIR` ou o diretório da aplicação se ausente. O histórico privado exige `TWR_PRIVATE_DIR` e nunca usa a pasta compartilhada como alternativa. O adaptador só aceita identificadores de 64 dígitos hexadecimais. Os leitores conferem o conteúdo. A seleção é capturada na construção do serviço e cada artefato é carregado sob demanda. Para mudar a seleção, criar uma nova instância do host.

Uma versão opcional ausente preserva o comportamento anterior. Um arquivo selecionado inválido falha ao ser consumido. A evidência opcional da abertura continua podendo ficar indisponível. Não recompor a carteira com outra versão para esconder uma falha. Consultas, comandos, relatórios, recuperação, rotinas e adaptadores de persistência usam a mesma seleção do host.

## Evidência do segundo recorte

- O [teste do binário de Application](../../tests/CompreiNoTopo.Tests/Application/ReleaseBoundaryTests.cs) detectou cinco tipos proibidos antes da alteração. Verifica também construtores que abrem caminhos e permite a leitura de `CurrentManagedThreadId` emitida pelo compilador em iteradores. Um leitor sobre o fluxo recebido pela porta é permitido.
- Os [testes de fontes](../../tests/CompreiNoTopo.Tests/Infrastructure/PortfolioReleaseTests.cs) cobrem seleções independentes, arquivo alterado, versão de origem e corte divergentes, ausência de montagem privada e versão da carteira na consulta fiscal. A [amostra compartilhada com Flutter](../../tests/CompreiNoTopo.Tests/Infrastructure/FinancialContractTests.cs) contém o exercício 2027 com corte em 12/03/2026, três períodos e revisão 19.
- Build Release sem avisos, 461 testes unitários, 46 integrações locais, dois testes de regras, 18 de autoridade, uma simulação de transição e sete verificações offline passaram. Os 12 relatórios mantiveram as contagens por ação e os resultados fiscais. As 3.402 consultas mantiveram a estrutura e os resultados após normalizar o projeto do emulador. As 174 medições existentes foram conferidas offline.
- As ocorrências monitoradas passaram de 26 para 22 na primeira parte e de 22 para 10 nesta. Saíram os 12 acessos diretos em seis arquivos de Application. Nesse ponto, restavam dez referências a infraestrutura em quatro arquivos de endpoints.

O ensaio usou dados sintéticos. Não houve repetição com arquivos privados de investidores ou mudança em produção. Para desfazer apenas esta parte, retornar ao código de `ce2fe3d` mantendo as configurações anteriores. Nenhum dado precisa ser convertido.

## Terceiro recorte · Endpoints de mercado, IA, administração e autenticação

A [composição do host](../../src/CompreiNoTopo.Api/Extensions/ServiceCollectionExtensions.cs) liga as [portas de mercado e análise](../../src/CompreiNoTopo.Application/Abstractions/MarketQueries.cs) aos mesmos serviços que atendem as rotinas. Isso preserva os caches, as travas e os intervalos de espera. A filtragem e a autorização HTTP continuam no host. Leituras com regras de negócio passam pelos casos de uso.

| Fluxo | Responsabilidade preservada |
|---|---|
| [Cotações](../../src/CompreiNoTopo.Application/UseCases/Market/QueryMarketQuotes.cs) | Até 105 símbolos válidos e distintos por requisição, divididos em lotes de 35 |
| [Eventos](../../src/CompreiNoTopo.Application/UseCases/Market/QueryCorporateEvents.cs) | Até 35 símbolos, seis consultas simultâneas e preferência do registro local em coincidência de tipo e data |
| [Perfil](../../src/CompreiNoTopo.Application/UseCases/Market/QueryAssetProfile.cs) | Atualidade dos indicadores, restrições de divulgação e distinção entre ausência, valor nulo e zero |
| [Análise de ativo](../../src/CompreiNoTopo.Application/UseCases/Market/AnalyzeAsset.cs) | Descartar avaliações enviadas pelo cliente. Anexar dados anuais apenas quando origem, ativo e método forem compatíveis. A resposta privada preserva o tratamento de erros do provedor |
| [Acesso e autorização](../../src/CompreiNoTopo.Application/Abstractions/InvestorSignIn.cs) | A descoberta usa opções públicas. A emissão e a troca usam a [implementação de códigos](../../src/CompreiNoTopo.Infrastructure/Auth/AuthorizationCodes.cs) com o armazenamento original. O endpoint não recebe chaves de assinatura ou o armazenamento diretamente |

Os tipos compartilhados de fundamentos estão em Application. A interpretação de HTML e as chamadas externas ficam nos adaptadores. As respostas heterogêneas de catálogo, calendário e IA mantêm os formatos existentes. O tempo limite dos [validadores gerados](../../src/CompreiNoTopo.Application/UseCases/Market/MarketSymbols.cs) é explícito para evitar uma consulta implícita à configuração global do processo.

### Verificação de fronteiras

O [teste de reflexão](../../tests/CompreiNoTopo.Tests/Application/EndpointBoundaryTests.cs) encontrou tipos de Infrastructure nas assinaturas e campos antes da extração. Ele inclui os tipos gerados pelo compilador. O [verificador de fontes](../../tools/architecture/check.cjs) também rejeita nomes qualificados e aliases, mesmo se alguém os incluir no inventário. A referência passou de dez para zero ocorrências monitoradas. Três dos dez imports eram redundantes.

Os [testes HTTP locais](../../tests/CompreiNoTopo.Tests/Infrastructure/EndpointPortTests.cs) exercitam as duas versões das rotas. Usam fontes sintéticas, transporte local e códigos de uso único em memória. Repetir os comandos de [E01](../referencia/contratos.md), conferir a matriz de acesso e comparar a captura com o Flutter. Não publicar nesta etapa. Para desfazer só este recorte, retornar a `f984d77`. Os dados e as configurações de implantação permanecem iguais.

**Resultado local em 26/12/2026.** Build Release sem avisos, 470 testes unitários e 46 integrações aprovados. Os 47 testes focados incluem oito casos HTTP novos. A captura manteve 86 rotas e 58 operações públicas. Passaram os testes de regras, autoridade e transição. Os 12 relatórios preservaram os resultados fiscais e as contagens por ação. As 3.402 consultas permaneceram equivalentes e as 174 medições da E06 foram conferidas offline.

## Auditoria funcional · Resposta do provedor de IA

Em 27/12/2026, o [adaptador Gemini](../../src/CompreiNoTopo.Infrastructure/Ai/GeminiAiService.cs) passou a verificar os campos obrigatórios do formato solicitado antes de construir a análise de ativo ou o boletim. Valida textos, listas de textos e sentimento. Dados insuficientes para análise histórica continuam sinalizados por `insufficientData` em uma resposta válida. O importador mantém a validação própria.

Corpo incompleto ou inválido resulta em 502 pelo tratamento existente de `AnalysisUnavailableException`, sem incluir o corpo do provedor ou iniciar uma chamada adicional. Manter os aliases, o escopo de investidor e os cabeçalhos de privacidade. Os [21 testes de IA e privacidade](../../tests/CompreiNoTopo.Tests/Infrastructure/PrivateInsightsTests.cs) incluem 16 novos casos, com transporte simulado. Os quatro ensaios HTTP das duas rotas e dos aliases retornavam 200 e passaram a retornar 502. Build Release sem aviso e 486 testes fora de Integration aprovados. A captura manteve 86 rotas e 58 operações públicas. Reversão local pelo commit deste recorte, sem migração de dados.

## Ativos · Ordens e reversões em 27/12/2026

O [teste HTTP de ordens](../../tests/CompreiNoTopo.Tests/Infrastructure/AssetOrderJourneyTests.cs) usa o host de testes, repositório em memória e fontes locais. Não altera as rotas nem o código de produção. Registra o titular para o cliente e confere revisão, recibo, ID da transação, valores persistidos, cobertura e projeção após cada sucesso. Repetir cada mutação com a mesma chave deve devolver o mesmo recibo sem nova escrita.

| Revisão | Evidência sintética |
|---|---|
| 17 → 18 | Comprar dez unidades a 10,125 com 0,75 de taxa resulta em custo de 102,00. |
| 19 | Aporte concorrente de 200,00. Venda com a revisão 18 recebe 409 e preserva o livro. |
| 20 → 22 | Após releitura, vender 2,5 a 12,346 com bruto de 30,86 e taxa de 0,12 deixa 7,5 unidades e custo de 76,50. Desfazer pelo ID restaura 102,00. A nova venda recebe outro ID. |
| 23 → 24 | Retirar 120,00 com taxa de 2,50 preserva 80,00 de principal. Desfazer restaura 200,00 e mantém a venda anterior. |

O teste roda na suíte regular. A captura é opcional. Para reproduzir no app, executar na raiz da API em PowerShell e copiar o arquivo gerado para `build/e0710-orders.json` do Flutter. O procedimento do cliente está em `openspec/changes/archive/2026-12-29-e07-ativos/proposal.md` do app.

```powershell
$env:CNT_ASSET_ORDER_CAPTURE = Join-Path $env:TEMP "e0710-orders-$([guid]::NewGuid()).json"
try {
    dotnet test CompreiNoTopo.sln -c Release --filter FullyQualifiedName~AssetOrdersPreserveGrossAmountsIdentitiesAndRevisions
    if ($LASTEXITCODE) { throw "Falha no ensaio de ordens" }
    Get-Item -LiteralPath $env:CNT_ASSET_ORDER_CAPTURE
} finally {
    Remove-Item Env:CNT_ASSET_ORDER_CAPTURE
}
```

Passaram o ensaio isolado e os 487 testes fora de Integration, incluindo esse ensaio. As 86 rotas e as 58 operações públicas permaneceram estáveis. A captura foi validada pelo cliente local. Reversão restrita ao teste e à documentação, sem migração.
