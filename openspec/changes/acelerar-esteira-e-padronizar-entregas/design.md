# Plano de qualidade · API .NET 10

## Decisão

Atacar o tempo do caminho mais lento sem retirar provas. Manter os nomes dos checks exigidos na main, a validação em todo PR e o fallback completo no deploy. Não confiar em binários enviados pelo PR para assinar ou publicar. O [guia de entrega](../../../CONTRIBUTING.md) vale também para correções pequenas e código gerado. As [tarefas](tasks.md) distinguem o que entra nesta entrega das próximas etapas.

## Diagnóstico de 31/12/2026

Primeira coleta de 100 execuções do repositório via GitHub Actions. Duração em segundos de `createdAt` a `updatedAt` de execuções concluídas com sucesso, em ordem crescente, posição `ceil(p × n)`. Cancelamentos, erros e execuções abertas ficam fora dos percentis. São execuções, não PRs únicos.

| Workflow | n | Mediana | p90 |
|---|---:|---:|---:|
| PR | 41 | 297 | 363 |
| Publicação da API | 24 | 194 | 219 |

Nos [oito sucessos mais recentes](https://github.com/brunoborghi/comprei-no-topo-api/actions/runs/52969614920) da coleta, de 52955647636 a 52969614920, a mediana da soma dos tempos dos jobs foi 1.168 s. As medianas por job foram 254 s em build e unidade, 259 s em Recovery, 192 e 252 s nos dois grupos de carga e 161 s nos demais. O segundo passe com cobertura acrescentava 72 s em série. Em três publicações recentes, a etapa que compila, verifica e promove levou mediana de 149 s. Preservar as sondas e a reversão.

Na base `1182780`, há 258 arquivos C# em src, 15 acima de 500 linhas e nenhum acima de mil. Priorizar a separação por responsabilidade em `PortfolioConsolidationEngine.cs` (788), `FirestoreSharedMarketRepository.cs` (774), `GeminiAiService.cs` (752) e `TreasuryPriceService.cs` (699). Tamanho orienta revisão, não determina defeito. O inventário de dependências proibidas está zerado. A captura conjunta classifica 114 rotas. Políticas, contratos e corpos livres exigem revisão além da contagem.

## O que muda na execução

- Separar cobertura em runner próprio. Os testes de limite do IL seguem na suíte sem instrumentação. A cobertura exclui somente os dois grupos de inspeção do IL, como antes. O build regular reprova avisos e a comparação de captura permanece obrigatória.
- Workload 1 executa inclusão e dois cenários de blocos. O 2 recebe referência, extrato, blocos otimizados e qualquer caso sem partição. O 3 recebe abertura e comandos. Cada um mantém seu emulador com hash conferido. Mínimos 3, 3, 2 e comparação dos oito arquivos. Sem `-Part` o executor local continua integral.
- Apenas o grupo com Rules instala seu SDK. O agregador exige unitários, cobertura, nove TRX de integração, Rules e amostras financeiras. Recovery continua inteiro, inclusive o cenário de 20 mil registros. Nenhuma mudança em WIF, tráfego, sincronização, Rules ou dados.

Os dois repositórios conferem o índice contra nomes de arquivos sensíveis e marcadores de chave privada, executam OpenSpec 2.4.1 estrito e consultam em paralelo os metadados independentes da CI anterior. A verificação de árvore, atualização com a main e último resultado continua obrigatória para reaproveitar o PR. Erro de consulta exige nova verificação.

## Medição e reversão

Metas propostas para os próximos 20 PRs aprovados com a mesma matriz, mediana ≤ 253 s e p90 ≤ 325 s. Publicação com p90 no máximo igual ao inicial. Acompanhar também falhas, cancelamentos, fila do primeiro job e soma dos segundos em runner. A amostra de oito detalha o custo inicial, não o faturamento. Revisar a divisão se a mediana da soma crescer acima de 15% ou a fila anular o ganho.

```sh
gh run list --workflow ci-pr.yml --event pull_request --limit 100 --json databaseId,createdAt,startedAt,updatedAt,headSha,conclusion
gh run view <id> --json jobs
```

Comparar execuções com mesma revisão de workflow e identificar cache frio, novas suítes e concorrência. Uma execução verde comprova o funcionamento. Só a série permite concluir sobre tempo. Se houver perda de cobertura, bloquear o merge e corrigir. Se a divisão piorar, reunir a carga sem partição, ajustar a lista de TRX em conjunto e devolver a cobertura ao fim da suíte sem instrumentação. Reverter via PR, sem tocar em produção, segredos ou banco.

## Experimento com a recuperação

A [primeira execução](https://github.com/brunoborghi/comprei-no-topo-api/actions/runs/52996157668) passou em 276 s, com 1.823 testes unitários aprovados. Unidade e cobertura levaram 183 s e 153 s em paralelo. As cargas levaram 150, 207 e 164 s. Recovery terminou por último em 251 s. A soma de jobs foi de 1.264 s.

Na [segunda execução](https://github.com/brunoborghi/comprei-no-topo-api/actions/runs/52998910800) a massa de 20 mil registros ficou em runner próprio e as outras oito provas foram para a fila de Workload 1. O emulador local confirmou os mesmos nove nomes e as três amostras. No GitHub a CI passou em 315 s, com 271 s em Recovery. A soma chegou a 1.379 s, 18% acima da referência de 1.168 s. A variação de máquina impede atribuir a diferença à divisão. Sem ganho observado, retiramos esse filtro por nome de teste e mantivemos a suíte integral.

Próxima medição proposta para a tarefa 1.5. Separar preparação, prévias, limpeza, restauração e leitura final pelos marcadores existentes no TRX. Em uma execução local isolada, as quatro prévias levaram juntas cerca de 93 s. Comparar com Linux antes de alterar a estratégia. Preservar tamanhos, ordem das retenções, interrupções e recibos.

## Limite do controle

Uma regra no próprio repositório também pode ser editada por quem propõe o PR. Nomes de check estáveis não comprovam sozinhos o conteúdo executado. Revisar separadamente alterações em workflows, verificadores, referências, permissões ou exceções. Avaliar verificação gerenciada fora do ramo proposto com o mantenedor, sem impor um segundo revisor no fluxo individual. Um resultado sintético não encerra homologação em conta ou aparelho real.
