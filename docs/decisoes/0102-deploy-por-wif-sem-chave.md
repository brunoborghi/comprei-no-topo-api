# 0102 · Deploy por WIF, sem chave estática

Para quem cuida do deploy ou das rotinas. Ao fim, você sabe por que não existe arquivo de credencial para copiar.

- **Estado:** em vigor
- **Data:** 2026-12-20
- **Origem:** [segurança](../arquitetura/seguranca.md), [publicar no Cloud Run](../guias/deploy.md) e o primeiro commit do repositório

## Contexto

O GitHub Actions precisa publicar no Google Cloud e disparar as coletas. O repositório é público. Uma chave JSON de conta de serviço não expira sozinha, vale de qualquer lugar e costuma vazar por log ou cópia.

## Opções

1. **Chave JSON guardada como segredo do GitHub.**
2. **Workload Identity Federation (WIF):** o GitHub emite um token curto para aquela execução, e o Google confere de onde ele veio.

Os documentos registram a escolha, sem comparar as duas.

## Decisão

Opção 2, no deploy e na entrada privada do executor. As rotinas usam também o OIDC do GitHub para se identificar na própria API, no lugar do antigo segredo compartilhado `MARKET_SYNC_SECRET`.

## Consequências

- Não há chave para girar, guardar ou revogar. O que existe é uma regra de confiança no Google Cloud.
- A credencial só vale durante a execução. Rodar o deploy da própria máquina exige outra identidade autorizada.
- Cada rotina só aciona a rota do próprio workflow, a partir da `main`. Um ramo ou um fork não consegue.
- Renomear um workflow de rotina quebra a autorização dele. O nome do arquivo faz parte da identidade.
- O deploy remove `MARKET_SYNC_SECRET` da revisão se ainda o encontrar.

Conferido em 2027-01-02.
