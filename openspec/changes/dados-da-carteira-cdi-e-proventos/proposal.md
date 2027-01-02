# Proposta: Dados da carteira, CDI do mês e proventos sem resposta (API)

## Por quê

Um diagnóstico só de leitura, em 02/01/2027, achou três defeitos que deixam dados da carteira incompletos:

- **Um dia sem taxa anula o CDI do mês.** Faltava só a taxa de 31/12/2026, ainda não publicada, e dezembro inteiro ficou sem CDI.
- **O ano da primeira compra fica sem CDI.** O mês da compra saía sem CDI quando ela não era no dia 1º. O app compõe os meses e anula o ano se faltar um.
- **Um ativo que sai do lote da BRAPI deixa a coleta pendente toda noite.** A BRAPI respondeu uma vez que ele não tinha provento algum e depois passou a omiti-lo. Ele contava como lacuna para sempre.

## O que muda

1. **CDI ainda não publicado.** A última taxa publicada vale para os dias úteis depois dela, por até 7 dias corridos, o mesmo limite de `dailyTwr`. O mês sai com `cdiState = carried_cdi`. Falta no meio da série continua sem valor.
2. **Mês sem dia útil decorrido.** Continua sem valor, agora com `cdiState = no_business_day`, para não ser confundido com falta de dado.
3. **Mês da primeira compra.** O CDI conta desde o dia da compra, no ativo. Na classe e na carteira, desde a compra mais antiga.
4. **Omissão depois de resposta vazia.** O ativo conta em `empty` e não deixa a coleta pendente, se a última resposta guardada não tinha evento e nenhuma fonte tem provento dele.

## O que o app precisa ler

Campo novo e opcional `cdiState`, texto, em dois lugares:

- `consolidatedSummary.returns.{portfolio,classes[],instruments[]}.points[].input.cdiState`, sobre `cdiPct`;
- `consolidatedSummary.returns.managementScope.months[].cdiState`, sobre `commonCdiPct`.

| `cdiState` | `cdiPct` | Como tratar |
|---|---|---|
| ausente | número | Taxa publicada em todos os dias úteis |
| `carried_cdi` | número | Mês estimado: mostrar com a marca. Entra na composição |
| `no_business_day` | nulo | Nenhum dia útil decorrido: pular o mês ao compor ano e janelas, sem anular o resto |
| ausente | nulo | Falta dado: o ano e a janela continuam sem CDI |

Um período é estimado quando contém um mês `carried_cdi`. O mês em curso costuma ter essa marca, porque a taxa do dia sai depois. O app pode omiti-la ali. Um valor desconhecido deve ser tratado como ausente.

O app não precisa de mudança para a correção 3: o mês da compra passa a vir com número.

## O que não muda

- Retorno, saldo e qualidade de ativos, classes e carteira. `dailyTwr` e as curvas de renda fixa.
- O CDI de todo mês com as taxas publicadas e sem primeira compra no meio dele.
- Ativo que já teve provento e deixou de vir continua em `gaps` e pendente, se a B3 também recusar.

## Medição

Sem medição nova: a mudança corrige cálculo e coleta no servidor, sem tela, ação da pessoa ou evento novo.

## Impacto

- Especificações: `portfolio-api-and-persistence` e `market-data-pipeline`.
- Contrato HTTP: um campo opcional novo em `ReturnInput` e em `ManagementMonth`. Nenhuma rota, status ou campo existente muda. Cliente antigo ignora o campo.
- Dados: o campo entra no documento de retornos na próxima consolidação. Documento anterior continua legível. Sem migração.
- App: `openapi.yaml` e a cópia da captura ficam no repositório do app e entram na mudança de mesmo nome lá.
- Reversão: voltar a revisão. A versão anterior ignora o campo gravado e recalcula na consolidação seguinte.
- Depois do merge, faltam a revisão nova do executor de rotinas e o recálculo da carteira.
