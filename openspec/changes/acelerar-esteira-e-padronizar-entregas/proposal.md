# Acelerar a validação e padronizar as entregas de .NET 10

## Why

Nos últimos 100 eventos coletados em 31/12/2026, 41 execuções bem-sucedidas de PR tiveram mediana de 297 s e p90 de 363 s. A cobertura repete a suíte na mesma fila, e duas massas disputam o fim da validação. O aceite precisa sobreviver à troca de ferramenta, assistente ou autor. O levantamento e os critérios estão no [plano](design.md).

## What Changes

- Manter o nome e a obrigatoriedade do resultado final. Executar cobertura em binários isolados, dividir a carga em três e exigir os relatórios de cada grupo.
- Validar OpenSpec estrito e as regras de engenharia em todo PR. Preservar a CI de contingência no deploy.
- Registrar todas as mudanças em aberto no [inventário](pendencias.md), com responsáveis por área, critérios de saída e dependências. Cada mudança de produto conserva seus cenários e tarefas.

## Impact

Afeta `repo-governance-and-cicd`, workflows, verificadores e instruções. Não altera dados, contratos de negócio, identidade visual ou destino de publicação. Mais paralelismo pode aumentar minutos de runner. Acompanhar fila, duração e consumo separadamente. A mudança irmã em `comprei-no-topo-app` é independente para CI.
