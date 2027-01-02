# 0006 · Contratos num lugar só

Para quem vai mudar rota, campo ou coleção. Ao fim, você sabe onde o contrato mora e o que impede a API de se afastar dele.

- **Estado:** em vigor
- **Data:** 2026-12-29
- **Origem:** [especificação da API](../../openspec/project.md) e [contratos e testes](../referencia/contratos.md)
- **Par no app:** decisão de mesmo número

## Contexto

App e API são entregues em repositórios e horários diferentes. Uma cópia do contrato em cada lado envelhece em silêncio: os testes dos dois passam e a tela quebra.

## Opções

1. **Uma cópia em cada repositório,** sincronizada à mão.
2. **Gerar o contrato do código da API.** Ele descreveria o que a API faz, não o que ela deveria fazer, e um erro viraria contrato.
3. **Um contrato no app, conferido contra uma captura da API.**

Os documentos registram a decisão, não a comparação. As duas primeiras são as alternativas conhecidas.

## Decisão

Opção 3. `openapi.yaml` e `firestore-contract.json` moram em `openspec/contracts/` do app. A API mantém `tests/CompreiNoTopo.Tests/contracts.runtime.json`, a captura do que ela serve, com um hash revisado em `tools/architecture/runtime.sha256`. O app compara os dois.

## Consequências

- Mudar a API sem mudar a captura reprova a CI daqui. Mudar a captura sem o contrato reprova a de lá.
- Uma entrega que mexe no contrato tem uma mudança com o mesmo nome em cada repositório.
- A captura nunca é regravada para calar um teste. O passo a passo está em [Atualizar um contrato](../referencia/contratos.md#atualizar-um-contrato).
- Estas páginas não repetem lista de rotas nem de campos: apontam para o contrato.

Conferido em 2027-01-02.
