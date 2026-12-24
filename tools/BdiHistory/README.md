# Carga histórica do BDI para a janela de 5 anos

Rotina avulsa do projeto comprei-no-topo-api para 1.260 pregões encerrados em 21/12/2026. O serviço web e o agendamento diário continuam independentes. Apenas os estágios publish e coverage alteram o Firestore. Requer permissão para coletar o BDI e acesso ao bucket privado do projeto. Os custos são os de execução, armazenamento e tráfego do Google Cloud.

O estágio publish grava as datas em falta em MissingSessions. Para uma importação já publicada sem esse campo, execute `run_stage coverage "$digest"` antes de verificar. A migração confere o relatório, a importação e os saldos e atualiza somente esse campo. A API reserva uma posição por pregão ausente e remove a lacuna quando chega o dado.

## Reproduzir no Cloud Build

Use um prefixo privado exclusivo por carga. Execute a partir de tools/BdiHistory. O código, as versões do Python e as dependências pertencem ao job, sem instalação na API.

```bash
project=comprei-no-topo-api
root=gs://comprei-no-topo-api-market-213953763714-us-west2/bdi/history/NOVA-CARGA
run_stage() {
  gcloud builds submit . --project="$project" --region=southamerica-east1 \
    --gcs-source-staging-dir="$root/src" --config=cloudbuild.yaml \
    --substitutions="_MODE=$1,_ROOT=$root,_REPORT=${2:-}" --suppress-logs
}
run_stage calendar_b3
run_stage collect
run_stage supplement
run_stage repair
run_stage exceptions
run_stage audit
```

Confira no Cloud Logging a linha REPORT da auditoria e revise os documentos JSON e CSV em audits/ com esse identificador. O CSV registra por dia os saldos em milhares de reais, a origem, as bases de cálculo e os motivos das lacunas. A execução em produção usa o identificador exato do relatório revisado.

```bash
run_stage publish "$digest"
run_stage verify "$digest"
```

O estágio calendar_b3 usa as datas das negociações à vista do COTAHIST. Apenas os PDFs do BDI fornecem compras e vendas. Cada acumulado é identificado pela data da tabela e registrado com página e hash do PDF. O coletor guarda os valores extraídos por mês, sem armazenar todos os PDFs. Uma nova execução pula os meses já baixados. A recuperação procura nos capítulos e no boletim completo os casos com falhas de leitura.

Os dados de março de 2022 publicados nos dois formatos são conciliados pela preferência pelo arquivo eletrônico revisado. No mesmo mês, só há diferença diária entre pregões consecutivos da mesma metodologia. A primeira referência da nova metodologia sem base comparável permanece vazia. Os registros anteriores à revisão são os publicados na época, sem ajuste estimado. Clubes, empresas, instituições financeiras e outros ficam no grupo residual quando aparecem separados. A B3 descreve a [mudança de critério](https://www.b3.com.br/pt_br/market-data-e-indices/servicos-de-dados/market-data/consultas/mercado-a-vista/dados-de-mercado/).

O estágio publish valida o hash, a sobreposição e os limites da auditoria. Uma transação adiciona somente datas ausentes em market/shared/investorFlow/daily e cria imports/{digest} abaixo do documento, com o estado anterior, as decisões de conciliação e as lacunas. A leitura final compara a série inteira com a união esperada. O cache da API pode durar cinco minutos. Não use uma restauração cega do estado anterior após novas sincronizações diárias.
