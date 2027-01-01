# Proposta: Jornada de IA, a Bússola (API)

## Por quê

A IA da API hoje são três rotas sem memória: análise do ativo, resumo do dia e mapeamento de importação. Cada chamada gasta cota, nada fica guardado, e não há limite por titular além do ritmo por minuto. O app passa a ter a Bússola (mudança de mesmo nome em `comprei-no-topo-app`), que precisa de texto da IA guardado por titular e de um teto que mantenha o custo em zero.

## O que muda

A regra da mudança inteira: **o cálculo acha, a IA narra**. A API recebe resumos sem reais e sem quantidades, pede ao modelo um texto curto, confere o texto e o guarda.

- **Carta da semana.** Uma por titular por semana, escrita a partir dos achados que o app calcula. Guardada e servida ao mesmo titular.
- **Explicação de pergunta.** Texto curto para uma de seis perguntas prontas, guardado por pergunta e por revisão da carteira.
- **Tese por ativo.** O titular grava uma frase. A API a confere contra os fundamentos públicos do ativo uma vez a cada dado trimestral novo.
- **Balanço em linguagem simples.** Resumo do último trimestre de uma ação, só com dado público, gerado uma vez por ativo e por trimestre e compartilhado entre as contas.
- **Achados vistos.** A lista dos achados que o titular já viu, para o selo de novidade valer em qualquer aparelho. Sem IA.
- **Teto diário.** Um limite de chamadas ao modelo por titular e um limite total, os dois na configuração da plataforma, valendo para todas as rotas de IA.
- **Conferência do texto.** Regras comuns: tamanho, sem valor monetário, sem recomendação, sem percentual que não esteja entre os enviados. Texto reprovado não é guardado nem devolvido.

## O que não muda

- Custo zero: só os modelos gratuitos configurados, com a mesma reserva e a mesma pausa.
- A chave do Gemini continua só no serviço HTTP. O executor de rotinas não a recebe, e nada é agendado: tudo é gerado sob demanda.
- As três rotas atuais e o apelido `/api/ai`. As rotas novas existem só em `/api/v1/ai`.
- Nenhum prompt e nenhuma resposta em log. A contagem de uso continua sem texto.
- Nenhuma resposta personalizada em cache compartilhado.
- O banco nomeado do app e as regras dele.
- Nenhuma escrita da IA na carteira.

## Impacto

- **Specs:** `ai-orchestration` (um requisito alterado, dois novos) e a capacidade nova `investor-insights`.
- **Código novo:** casos de uso em `Application/UseCases/Insights/`, portas em `Application/Abstractions/`, adaptadores Firestore, regras de texto em `Infrastructure/Ai/`, rotas em `Api/Endpoints/InsightEndpoints.cs`.
- **Código alterado:** `IInvestorAnalysis` e `GeminiAiService` (quatro operações novas), `JourneyNote` (passa a usar as regras comuns, sem mudar de comportamento), `SettingsCatalog` (duas chaves), `access.csv`, a lista de grupos do reset.
- **Banco da API:** três coleções por titular (`letters`, `answers`, `theses`), um documento de achados vistos (`compass/seen`), uma de contagem (`aiDays`) e uma compartilhada (`market/shared/earningsNotes`).
- **Contrato:** rotas novas na captura `contracts.runtime.json`, copiada para o app.
- **Custo:** leituras e gravações do Firestore na casa de dezenas por titular por dia, dentro da faixa gratuita para a escala de até 10 pessoas.

O desenho está em [design.md](design.md) e a ordem em [tasks.md](tasks.md). As decisões do titular estão em `openspec/changes/jornada-de-ia/decisoes.md`, no repositório do app.
