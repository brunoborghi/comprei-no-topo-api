# Edição de lançamentos

Desenho e contrato da correção de um lançamento já registrado. A parte da API está implementada. A parte do app (seção 7) é uma lista para uma entrega própria em `comprei-no-topo-app`. Escrito em 29/12/2026, sobre a `main` `f4007ee`.

## 1. Problema

A carteira tinha inclusão e exclusão de lançamento, sem correção. Quem errava a data precisava excluir e registrar de novo, em duas operações, com outro ID. O app também não oferece ação sobre um lançamento antigo: a exclusão só aparece como "Desfazer" logo depois da inclusão.

## 2. O que muda em um lançamento

`PUT /api/v1/portfolio/transactions/{id}` troca o conteúdo de uma linha em uma única revisão. O ID e a data de criação ficam, porque notas fiscais, links e recibos apontam para o ID.

| Campo | Edita | Regra |
|---|---|---|
| Data | Sim | Dia existente, `YYYY-MM-DD`, de 1900 a 2200. Data futura é aceita, como na inclusão |
| Tipo | Sim | Grafia exata do contrato. O grupo acompanha o tipo quando ele muda |
| Quantidade e preço | Sim | Não negativos, ou `null` quando não existem. Compra e Venda exigem quantidade |
| Total e taxas | Sim | Não negativos, duas casas. Zero só em desdobramento, grupamento e bonificação |
| Notas | Sim | Texto sem espaços nas pontas. Pode ser vazio |
| Ativo, classe, moeda | Não | Outro ativo é outro lançamento: excluir e registrar |
| Situação, fator do evento, produto personalizado, curva, `externalId` | Não | Ficam como estavam. O fator sai se o tipo deixar de ser desdobramento ou grupamento |

Um valor que já era exceção (total zero, compra sem quantidade) pode permanecer se o tipo não mudar. Quantidade × preço não é comparado com o total: a carteira já aceita essa diferença na inclusão.

## 3. Lançamentos bloqueados

Valem para editar e para excluir. A resposta é 422 `transaction_locked`, com o motivo em `reason`.

| `reason` | Lançamento | Por que |
|---|---|---|
| `plan_statement` | Linha gravada pelo extrato do plano (`ifm:…`) | O extrato confere a posição inteira. Uma linha alterada faria o próximo extrato não conciliar |
| `plan_pending` | Contribuição do plano à espera da cota (`…:pendente`) | O próximo extrato a troca pela linha definitiva |
| `imported` | Qualquer outra linha com `externalId` | A identidade evita a duplicata na reimportação. A linha corrigida seria ignorada e a excluída voltaria. O ajuste privado de retornos também é conferido contra essas linhas |
| `conversion` | As duas pontas de uma conversão | Só fazem sentido juntas, no mesmo dia e com o mesmo valor |

A exclusão pelo extrato e pela reversão de migração não passa por este bloqueio: essas rotas trocam o conjunto inteiro.

## 4. Consistência com o resto do livro

A API compara o livro antes e depois da alteração e só recusa o que **piora**. Um livro que já tinha um problema antigo continua corrigível.

| Código 422 | Recusa quando |
|---|---|
| `position_oversold` | Alguma venda passa a vender mais do que havia **no dia**, mesmo que a posição final feche. Zerar a posição é permitido. A ordem do dia é a do cálculo: compra, evento, venda |
| `plan_units` | O ativo é mantido em cotas do plano e a linha não corresponde a uma cota guardada |
| `amortization_unmatched` | Uma amortização fica sem posição de renda fixa ou sem contrato que amortiza |
| `conversion_broken` | Uma conversão que fechava deixa de fechar |
| `product_missing` | A linha vira compra e o produto personalizado não existe mais |

A retirada de "Renda Fixa" e "Previdência / Outros" fica fora do teste de venda a descoberto, porque o valor retirado inclui rendimento.

## 5. O que é recalculado

A edição passa pelo mesmo recálculo da inclusão (`AddTransactionUseCase.RecalculateAsync`), sobre o livro com a linha trocada no mesmo lugar.

| Alteração | Efeito |
|---|---|
| Data | Caixa sai de um mês e entra no outro. Retornos são refeitos desde o primeiro mês afetado. Proventos usam a quantidade na nova data |
| Quantidade | Posição, preço médio, proventos por quantidade, retornos e risco |
| Preço | O registro, a variação do ativo, os retornos quando falta a cotação do período e, em dólar, o custo e o câmbio da compra |
| Total e taxas | Custo, caixa do mês, retornos, apuração fiscal |
| Tipo | Tudo o que o tipo antigo e o novo alimentam |
| Notas | Nenhum valor, exceto quando a curva da renda fixa foi escrita nas notas |

Posições, resumo, retornos, série diária de patrimônio e o índice por dia são gravados na mesma transação da linha e do recibo. Outros ativos não mudam. O teste compara o resultado com o de um livro que sempre teve o valor certo: retornos, pontos mensais e posições são iguais.

Nos blocos diários, só os dias de origem e destino são reescritos. Na outra forma, só o documento da linha. Campos que a API não conhece são preservados.

**Custo.** Nenhuma consulta nova e nenhum trabalho depois da resposta. Uma edição lê o que a inclusão já lê: recibo, revisão e livro completo (ou a cópia da mesma revisão em memória), em páginas de até 250 documentos ordenadas por ID, sem índice novo. Grava a linha (no máximo os blocos de dois dias), as posições e a projeção.

## 6. Contrato HTTP

```http
PUT /api/v1/portfolio/transactions/{id}
Authorization: Bearer <token com portfolio:write>
Idempotency-Key: 5f1c…
X-Expected-Revision: 41
Content-Type: application/json

{"date":"2026-02-10","type":"Compra","quantity":10,"unitPrice":10,"totalBrl":100,"feesBrl":0,"notes":""}
```

Os sete campos são obrigatórios. Um campo ausente ou desconhecido é recusado, para que uma versão antiga do app não apague um valor sem avisar. Os dois cabeçalhos são obrigatórios, mesmo com `Portfolio:RequireVersionedCommands` desligado. No `DELETE`, continuam opcionais enquanto essa opção estiver desligada.

| Status | Corpo | Significado |
|---|---|---|
| 200 | `transaction`, `consolidatedAssetsCount`, `updatedAt`, `receipt` | Gravado. `receipt.action` é `edit` |
| 200 | `receipt` | Repetição da mesma chave com a mesma carga. Nada é gravado de novo |
| 400 | `error` | Campo inválido, ausente ou não editável |
| 401, 403 | | Sem identidade, sem o escopo ou fora da lista |
| 404 | `error` | Não existe nesta conta. O lançamento de outra conta responde igual |
| 409 | `code: portfolio_conflict` | Revisão vencida, chave já usada com outra carga ou carteira à espera de reconciliação |
| 410 | `code: operation_expired` | Recibo com mais de sete dias |
| 422 | `code`, `reason`, `error` | Recusas das seções 3 e 4. Atualizar a carteira não resolve |
| 428 | `code: operation_precondition_required` | Falta a chave ou a revisão |
| 503 | | Banco indisponível ou lançamentos pausados. Resultado incerto: consultar `operations/{id}` |

Na matriz de acesso: `AllowlistedInvestor`, `portfolio:write`, `token`. Pelo critério de [E02](E02.md), altera um registro por vez.

O `DELETE` ganhou as recusas 422 das seções 3 e 4. O contrato publicado passou a declarar o corpo e os status que ele já devolvia.

## 7. O que o app precisa ganhar

Nada disto está implementado. Caminhos de `comprei-no-topo-app`, lidos em 29/12/2026.

**Onde entra a ação**

1. Gaveta de detalhe do extrato, `_transactionDetail` em `lib/features/dividends/presentation/pages/dividends_ledger_page.dart`. É o ponto principal: já abre com um toque na linha e o rodapé só tem "Abrir Raio-X". Acrescentar "Editar" e "Excluir".
2. Lista "Movimentações em …" do Raio-X, em `lib/features/assets/presentation/widgets/security_raiox_pane.dart`. As linhas não têm toque hoje. Abrir a mesma gaveta, sem criar outra.
3. Só mostrar as ações quando a linha é um lançamento do livro. A gaveta também abre proventos calculados, com ID `eventId#parcela`, que não se editam.

**Bloqueio na tela**

4. Com `externalId` preenchido ou grupo "Conversão", mostrar as ações desativadas com o motivo. A API continua sendo quem decide.

**Formulário**

5. Reaproveitar `quick_composer_sheet.dart` em modo de edição: campos preenchidos, ativo, classe e moeda travados. Enviar os sete campos, `null` em quantidade ou preço ausente.
6. Não enviar se nada mudou. A API aceitaria e avançaria a revisão.

**Confirmação**

7. Editar: mostrar antes e depois dos campos alterados. Se a data mudar de mês, dizer que o caixa e a rentabilidade dos meses serão refeitos.
8. Excluir: confirmar com ativo, data e valor. "Desfazer" depois da exclusão cria um lançamento com outro ID, e notas fiscais ligadas ao antigo não voltam.

**Envio e resposta**

9. `portfolio_operations.dart`: `settle()` trata toda ação diferente de `add` como exclusão. Com `edit`, o ID presente na carteira é o esperado. Sem essa correção, o app fica preso em "Aguardando atualização da carteira".
10. `portfolio_api_datasource.dart`: novo `updateTransaction`, pelo mesmo `write()`, com ação `edit`.
11. `portfolio_repository_impl.dart`: em 422, mostrar uma mensagem por `code` e `reason`. Hoje todo 422 vira "Revise os dados".
12. 409 `portfolio_conflict`: atualizar a carteira, reabrir o formulário com o que foi digitado e pedir nova confirmação. Não reenviar sozinho.
13. 428: erro do próprio app. Atualizar a carteira para obter a revisão. O `write()` não libera a tentativa neste status, e deve passar a liberar, porque nada foi gravado.
14. 503 e queda de rede: resultado incerto. Manter a tentativa e resolver por `operations/{id}`, como na inclusão.
15. Conta convidada, sem servidor: editar na cópia local com o mesmo formulário.

**Contrato e testes**

16. Atualizar `openspec/contracts/openapi.yaml` e a cópia da captura com o sha256.
17. Testes: ação ausente em provento calculado, bloqueio com motivo, 409 com o formulário preservado, resposta perdida recuperada em `edit`, 422 por código.

## 8. Limitações

- Não há histórico do valor anterior. Desfazer é editar de novo com o valor antigo.
- Uma edição sem diferença também avança a revisão.
- A edição durante uma importação em partes invalida as partes que faltam, como qualquer outra escrita.
- Um arquivo sem `externalId` importado de novo recria o valor antigo, porque a duplicata é reconhecida pelo conteúdo.
- Se a venda de um ativo já estava a descoberto, desfazer a compra que a cobriu depois é recusado.
- Uma linha manual de um ativo mantido em cotas do plano só é editada se corresponder a uma cota guardada, inclusive para mudar notas.
- Execução fiscal ligada a uma linha que deixou de ser compra ou venda é ignorada na leitura e recusada no próximo salvamento dos ajustes.
- Um saldo manual do ativo permanece como foi informado.
- As cópias de reset e de migração guardam o livro do momento em que foram feitas.

## 9. Decisões para o titular

1. **Lançamentos importados.** Ficam bloqueados. Em um livro que veio de importação, isso cobre a maior parte das linhas, e talvez a que motivou este pedido. Liberar a edição exige decidir o que fazer na reimportação e no ajuste privado de retornos. Liberar só a data e as notas é uma alternativa menor, com a mesma questão do ajuste privado.
2. **Venda a descoberto.** A edição e a exclusão recusam. A inclusão continua aceitando, como antes. Unificar é mudança de comportamento da inclusão.
3. **Histórico de correções.** Guardar o valor anterior exigiria uma coleção privada nova e regra de retenção.

## 10. Como reverter

1. Para interromper de imediato, `Portfolio:PauseTransactions` pausa inclusão, edição e exclusão.
2. Reverter o PR retira a rota e as recusas do `DELETE`. Não há migração: a linha editada tem o mesmo formato das outras e o recibo `edit` expira em sete dias.
3. Reverter o código não desfaz edições. O valor antigo volta com nova edição, antes de reverter, ou com exclusão e inclusão.
4. Se o app já tiver a ação, retirá-la antes.
