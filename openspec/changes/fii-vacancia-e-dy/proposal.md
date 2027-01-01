# Proposta: Vacância e DY do FII (API)

## Por quê

Na tela de um FII, a mesma vacância aparece com dois números e o DY aparece vazio no topo e preenchido na seção do fundo. A API causa os dois casos:

- **Vacância.** `vacancyPct` guarda duas grandezas. Em todos os FIIs é a física, pela área, da BRAPI. No BTLG11 era a financeira, do relatório do gestor, declarada na configuração, e a da BRAPI era retida.
- **DY.** `/fundamentals` lê a coleta do mercado inteiro da BRAPI. `/fii/{ticker}` pergunta pelo fundo. Quando a coleta falta ou tem mais de um dia, o DY sai vazio na primeira rota, e a resposta não diz por quê.

A vacância do gestor também só valia no mês exato do último informe da CVM, e sumia quando um informe novo saía.

## O que muda

- `vacancyPct` é sempre a física, em `/fundamentals/{ticker}` e em `/portfolio/fundamentals`.
- `financialVacancy`, campo novo e opcional de `/fundamentals/{ticker}`, traz a financeira, com mês, validade, origem e documento.
- O DY que faltar em um FII é completado pela leitura do fundo, com a data em `dividendYieldOrigin`. `/fundamentals/{ticker}` e `/profile/{ticker}` usam o mesmo número.
- `unavailable` diz se a coleta da BRAPI falta, se não tem o ativo ou se está vencida.

## O que não muda

- O DY da BRAPI de até um dia não é substituído. O vencido dá lugar ao da leitura do fundo.
- `DISABLED_FUNDAMENTALS` continua valendo para o DY e para as duas vacâncias.
- `/market/fii/{ticker}` e o DY de `/portfolio/fundamentals`.

## Impacto

- Especificação: `dados-de-mercado-public-and-dumps`.
- Contrato HTTP: três campos opcionais e três valores novos em `unavailable`. Sem rota ou status novo. O app publicado continua funcionando.
- Dados: nenhum documento muda de formato. O relatório já gravado com a vacância do gestor é lido sem ela.
- Consumo da BRAPI: a leitura do fundo é pedida só quando o DY falta ou está vencido. Os indicadores valem um dia e os informes, uma semana.
- Manutenção: a vacância financeira é digitada à mão. Não há fonte automática.
- App: mudança de mesmo nome para ler os campos.
- Reversão: voltar a versão. Não há dado a desfazer.
