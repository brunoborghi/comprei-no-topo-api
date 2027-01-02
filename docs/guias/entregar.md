# Entregar uma mudança

Para quem vai abrir um PR na API. Ao fim, você sabe o caminho do pedido até o merge e o que a CI exige.

## Passos

1. Na primeira vez, siga [Primeiro dia](../comecar/primeiro-dia.md). Depois leia [AGENTS.md](../../AGENTS.md): o que conferir antes de editar, onde cada código mora e o que o aceite exige.
2. Um comportamento novo ou alterado abre uma mudança em `openspec/changes/<nome>/`, conforme [a especificação da API](../../openspec/project.md). Se o contrato muda, siga [Atualizar um contrato](../referencia/contratos.md#atualizar-um-contrato).
3. Valide na sua máquina com [Testar a API](testar.md).
4. Abra o PR para a `main`, preenchendo o modelo de `.github/pull_request_template.md`.
5. Espere o check obrigatório `CI (.NET 10 Build & Test)`.

## O que a CI roda

A CI executa em paralelo os testes unitários e quatro grupos de integração (`Recovery`, duas metades de `Workload` e os demais). O check obrigatório `CI (.NET 10 Build & Test)` exige todos e compara os cenários do Workload. O deploy dispensa a repetição somente quando a CI do PR aprovou exatamente o mesmo código, conforme `tools/ci/reuse-verification.cjs`. Em caso de dúvida, executa a verificação completa.

- **CI seletiva:** um PR só de documentação (`docs/`, `openspec/`, Markdown da raiz) roda os verificadores e dispensa o build, os testes .NET e as integrações (`tools/ci/changed.cjs`).
- **Ramo atualizado não é exigido:** um PR pode entrar atrás da `main`. Nesse caso o deploy roda a verificação inteira antes de publicar.
- **Verificação na `main`:** se ela falha, nada é publicado e uma issue `main-quebrada` é aberta; um merge posterior aprovado a fecha (`tools/ci/main-alert.cjs`).
- **Verificadores:** o que cada um recusa e como rodá-lo está em [Verificadores](../referencia/verificadores.md).
- **Cobertura:** sai do workflow diário `coverage.yml`, que também roda sob demanda, e não mais de cada PR.

Como medir a esteira e os números de partida estão em [`docs/guias/esteira.md`](https://github.com/brunoborghi/comprei-no-topo-app/blob/main/docs/guias/esteira.md), no repositório do app.

## Depois do merge

O merge na `main` dispara o deploy. O que ele faz e o que precisa existir fora do repositório estão em [Publicar no Cloud Run](deploy.md). Os controles que continuam valendo depois do aceite estão em [Aceite e manutenção](../arquitetura/aceite-e-manutencao.md).

Conferido em 2027-01-02.
