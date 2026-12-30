# Limite do histórico na coleta oficial de proventos

## Por quê

A coleta oficial (`sync-official`) falhou em 29 e 30/12/2026 com `dividends` pendente. A B3 respondeu `200` às 20 consultas. O serviço recusava, sem registrar o motivo, todo histórico mesclado acima de 250 eventos. Desde 28/12 o histórico guarda os eventos de todas as fontes, e duas ações passaram desse número. Sem a correção, a coleta falharia todo dia, e o passo BRAPI da onda 1B de `brapi-fonte-principal` levaria outros ativos ao mesmo ponto.

## O que muda

- O limite do histórico gravado pela coleta oficial passa de 250 para 1.000 eventos por ativo, em proventos da B3 e da CVM.
- Toda recusa ou falha de publicação de proventos registra o motivo no log, sem o ticker.
- O workflow mostra a resposta completa também quando há pendência.

## O que não muda

- Fontes, precedência, janela conciliada, rotas e contrato. O app não muda.
- O diagnóstico administrativo por fonte continua limitado a 250 eventos por fonte na resposta. Esse limite não impede gravação.

## Reversão

Reverter o PR e publicar o executor. Nenhum dado precisa ser desfeito: um histórico maior já é gravado e lido pela API.
