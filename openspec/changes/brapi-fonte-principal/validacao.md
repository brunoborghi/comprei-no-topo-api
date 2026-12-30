# Validação: BRAPI como fonte principal da B3 (API)

## Onda 1A · Velas no intervalo pedido

Regressão vista em produção em 30/12/2026: no período 1M, o app mostrava "Série incompatível com a consulta" para ativo da B3. O app pede `range=1mo` com `interval=1h`; a API respondia `interval=1d`, da BRAPI, e `LoadMarketCandles` recusa a série com intervalo diferente do pedido. A falha era do plano. Pelo código, os índices só com fechamento tinham o mesmo problema em 1D, 5D e 1M.

Profundidade da BRAPI, por `referencia-brapi.md` (documentação, não sondagem): no plano Pro, 7 dias para todos os intervalos de 1m a 90m, `1h` incluído; um mês só no Business. Índice da B3 fora o `^BVSP` não tem intraday. As respostas gravadas são todas `5d` em `1d` e não provam o intraday.

| Período do app | Pedido | Ação, FII e `^BVSP` | IFIX, IDIV e SMLL |
|---|---|---|---|
| 1D | `1d` / `5m` | BRAPI | Yahoo |
| 5D | `5d` / `15m` | BRAPI | Yahoo |
| 1M | `1mo` / `1h` | Yahoo | Yahoo |
| 3M, 6M, 1A | `3mo`, `6mo`, `1y` / `1d` | BRAPI | BRAPI |
| 5A | `5y` / `1wk` | BRAPI | BRAPI |

Consulta direta ao Yahoo em 30/12/2026, com PETR4, `^BVSP`, IFIX, IDIV e SMLL: `1d/5m`, `5d/15m` e `1mo/1h` vieram com o intervalo pedido e as velas do período (141 em `1mo/1h`). No diário, os três índices só com fechamento vieram com uma vela: para eles o Yahoo não é reserva útil de 3M em diante.

Falta conferir: a BRAPI com chave em `5m` e `15m`, e em `1wk` para índice só com fechamento; e os sete períodos no app depois da publicação.

## Onda 1T · Regra de 2026 para os Fundos Listados

Consulta em 30/12/2026, para pessoa física residente no Brasil. Resultado: a tabela de `design.md` coincide com o texto vigente encontrado. Nenhuma alíquota foi ajustada.

| Ponto | O que a fonte oficial diz | Fonte |
|---|---|---|
| MP 1.303/2025 | O prazo de vigência terminou em 08/10/2025. A página da matéria no Congresso a mostra como sem eficácia | [Ato Declaratório do Presidente da Mesa do Congresso nº 67, de 14/10/2025](https://www2.camara.leg.br/legin/fed/atodecpm/2025/atodeclaratoriodopresidentedamesa-67-14-outubro-2025-798130-publicacaooriginal-176721-cn.html) e [tramitação](https://www.congressonacional.leg.br/materias/medidas-provisorias/-/mpv/169059) |
| FI-Infra, venda de cota | Alíquota de 0% para pessoa física (art. 3º, § 1º, I, "b"). O § 2º-A inclui nos rendimentos o ganho de capital na alienação de cotas | [Lei 12.431/2011, texto compilado](https://www.planalto.gov.br/ccivil_03/_ato2011-2014/2011/lei/L12431compilado.htm) |
| FI-Infra, na Receita | Alíquota de 0% para pessoa física nas cotas dos fundos dos arts. 2º e 3º da Lei 12.431 (perguntas 736 e 738, V) | [Perguntas e Respostas IRPF 2026](https://www.gov.br/receitafederal/pt-br/centrais-de-conteudo/publicacoes/perguntas-e-respostas/dirpf/p-r-irpf-2026-v1-00-2026-04-23.pdf) |
| Fiagro, venda de cota | 20% (art. 20-D). O FII tem a mesma alíquota no art. 18. Os dois artigos citam a MP 1.303 com vigência encerrada | [Lei 8.668/1993](https://www.planalto.gov.br/ccivil_03/leis/l8668.htm) |
| Fiagro no grupo dos FIIs | O ReVar tem um grupo de tributação "FII/Fiagro", a 20%, em operação comum e day trade, separado do grupo geral | [Manual do ReVar](https://www.gov.br/receitafederal/pt-br/assuntos/meu-imposto-de-renda/pagamento/renda-variavel/manual), atualizado em 20/12/2024 |

Limites da conferência:

- A alíquota zero do FI-Infra depende de o fundo cumprir o enquadramento da Lei 12.431 (art. 3º, §§ 3º a 6º). Nem a BRAPI nem a apuração verificam isso.
- A lei não trata do prejuízo de pessoa física em FI-Infra. Não compensar com nada é a decisão do titular e o lado conservador.
- A compensação de prejuízo entre FII e Fiagro vem do grupo único do ReVar. Não foi achada frase da Receita que a afirme com essas palavras. O manual foi lido por extração automática e é anterior a 2026.
- A Instrução Normativa RFB 1.585/2015 e a 2.312/2026 não abriram na consulta. A segunda apareceu na busca e o assunto dela não foi conferido.
- A busca não achou lei de 2026 que mude esses pontos. Isso não prova que não exista.

## Onda 1T · Regressão das demais classes

400 relatórios gerados de 200 carteiras sintéticas com `FIIs`, `Ações BR`, `ETFs`, `BDRs` e direitos, em 2025 e 2026, antes e depois do código. Iguais em tudo, fora a edição da regra e os dois campos novos vazios. Nenhum teste de imposto que já existia foi alterado.
