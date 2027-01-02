# 0002 · API .NET 10 como única porta para mercado e IA

Para quem pensa em chamar uma fonte de mercado ou a IA direto do app. Ao fim, você sabe por que toda chamada passa pela API.

- **Estado:** em vigor
- **Data:** 2026-12-20
- **Origem:** [estudo da migração para .NET 10](../historico/estudo-dotnet10.md) e [fontes de mercado](../arquitetura/fontes-de-mercado.md)
- **Par no app:** decisão de mesmo número

## Contexto

O protótipo servia a interface e as rotas `/api` num processo Node. O app Flutter em três plataformas precisava de um serviço estável. As fontes de mercado pedem chave, limitam o número de chamadas e respondem em formatos diferentes. A IA também pede chave. Uma chave dentro de um app distribuído deixa de ser segredo.

## Opções

1. **Manter o servidor Node do protótipo.** Um repositório só, mas preso ao ambiente do protótipo e com autenticação e limites feitos à mão.
2. **API própria em .NET 10 no Cloud Run.** Autenticação, limite de requisições e OpenAPI vêm do framework. O preço é manter um segundo repositório, ligado ao app pelo contrato.
3. **Chamar as fontes direto do app.** Sem servidor, mas com as chaves expostas e sem cota comum. O estudo não a considerou; está aqui para deixar claro o que se perde.

## Decisão

Opção 2. A API é a única que fala com fonte de mercado e com o Gemini. O servidor Node saiu do escopo.

## Consequências

- As chaves ficam no Secret Manager e só entram no servidor.
- A cota da fonte paga é contada num lugar só, para todos os usuários.
- Trocar de fonte não exige nova versão do app: muda a ordem no servidor.
- Se a API cai, o app fica sem mercado e sem IA. Por isso o deploy testa a revisão antes de dar tráfego a ela e volta à anterior se falhar.
- Toda mudança de rota passa pelo contrato, nos dois repositórios.

Conferido em 2027-01-02.
