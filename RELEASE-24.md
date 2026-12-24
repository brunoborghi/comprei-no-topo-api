# Etapa 2 · publicação da API e integração dos clientes

## Publicação

1. Antes do merge, verificar o CI do PR, registrar a revisão saudável do serviço comprei-no-topo-api-dotnet10 em us-west2, tráfego, configuração e banco Firestore selecionado. Conferir índices, transferências em curso e ausência de descarte habilitado. Não registrar segredos.
2. Conferir os arquivos de mercado disponíveis no runtime e os hashes configurados, incluindo RETURN_PRICE_SHA256, RETURN_MONTH_SHA256 e RETURN_EQUITY_SHA256. A imagem da API não promove a base privada de homologação. Validar a revisão dos relatórios existentes em conta de teste. Uma atualização de código não recalcula o histórico.
3. Após aprovação, integrar na main uma vez. Acompanhar deploy-cloudrun.yml até o teste de GET /api/v1/health. Não disparar um segundo deploy manual. Conferir revisão servindo tráfego, erros, latência e leituras do Firestore.
4. Validar GET /api/v1/portfolio sem sessão (401) e com conta de teste autorizada (200, private e no-store). Conferir o contrato abaixo, inclusive revisão inválida. Não executar limpeza ou restauração de carteira real como teste.
5. Para manutenção automática, iniciar com Portfolio__Maintenance=diagnose. Conferir acesso e índices no banco alvo, instância ativa e CPU fora de requisições antes de habilitar recover. Confirmar retomada em conta isolada sem cliente conectado. O worker não é um agendador externo e não executa com zero instâncias. Sem configuração fica inativo. Manter purge desligado até validar retenção e descarte separadamente.

### Reversão

Em falha de saúde, autorização, divergência de revisão ou duplicidade, interromper a promoção. Desativar manutenção na revisão afetada e verificar trabalhadores ainda ativos. Direcionar 100% do tráfego à revisão saudável registrada, conferir saúde e leitura autenticada. Preservar backups, recibos, travas e checkpoints. Não repetir mutações nem executar duas versões de recuperação concorrentes. Reverter o código via PR antes do próximo deploy. Reversão de tráfego não desfaz gravações.

## Especificação para Flutter e Web

Usar o Design System de cada cliente. No GET autenticado /api/v1/portfolio ler managementComparison opcional na raiz, ao lado de consolidatedSummary. Exemplo sintético de um mês com taxa parcial e outro indisponível

```json
{
  "managementComparison": {
    "managementOnly": true,
    "revision": "R1",
    "months": [
      {"month":"2026-01","subsetReturnPct":2.5,"included":3,"excluded":2,"estimated":1,"exclusionReasons":{"income_coverage":1,"rdb_deferred":1}},
      {"month":"2026-02","subsetReturnPct":null,"included":0,"excluded":1,"estimated":0,"exclusionReasons":{"missing_close":1}}
    ]
  }
}
```

- Associar por YYYY-MM e exigir managementOnly verdadeiro e revision igual a consolidatedSummary.returns.revision. A lista cobre apenas meses sem taxa integral. Priorizar sempre a taxa integral disponível, inclusive zero. Ausência do objeto preserva o comportamento anterior e as posições.
- Mostrar “Rentabilidade parcial” e “+2,50%” no primeiro exemplo. A taxa já está em percentual. Mostrar “3 de 5 instrumentos incluídos · 1 com estimativa”. O denominador é included + excluded, incluindo adiados. Não representar como percentual do patrimônio. Exibir selo de estimativa somente com estimated positivo.
- Com taxa nula ou ausente, mostrar “Indisponível” e uma interrupção no gráfico. Distinguir séries integrais e parciais por texto e traçado acessível. Nunca acumular meses parciais, preencher lacunas com zero ou alimentar totalProfitabilityPct, projeções ou apuração fiscal.
- Detalhar contagens por motivo. Traduzir rdb_deferred como RDB adiado, income_coverage como proventos incompletos, missing_open e missing_close como abertura e fechamento ausentes, conversion_basis e split_basis como base de conversão ou desdobramento pendente, unsupported_book como posição sem suporte e nonpositive_base como base não positiva. Agrupar códigos desconhecidos em “Outros motivos”.
- Para revisão anterior usar ?returnsRevision= com valor codificado. Em 409 returns_revision_unavailable, informar a indisponibilidade e oferecer a revisão atual. Descartar respostas antigas na troca de conta ou revisão. Respeitar máscara de valores, sessão e no-store. Não enviar dados da carteira à telemetria.
- Não pedir comprovantes para PTAX ou fração de IRDM11 nem informes anuais para desbloquear a comparação. Não lançar a fração como novo provento. A API determina a elegibilidade.
- Testar contrato antigo, revisão divergente, mês integral, parcial positivo, negativo, zero e nulo, motivo novo, troca de conta, erro e retomada. Validar leitor de tela, temas e larguras de 360, 390, 1200 e 1440 px. Registrar evidências sintéticas na matriz da change 24.

## TWR diário principal e controle Dietz

Ativação opcional após validar a referência no ambiente alvo. Manter o arquivo de preços em DIVIDEND_ARCHIVE_DIR com nome igual ao SHA-256 hexadecimal minúsculo seguido de .csv e definir DAILY_BRL_SHA256. Cabeçalho date,ticker,close, data ISO e preço BRL positivo com ponto decimal. Não repetir pares ou misturar preços já ajustados com splits aplicados pelo ledger.

Para a carteira de referência, gerar em local protegido o JSON com owner, from, through, transactionDigest, balances e payments. Usar TwrPrivateRelease.Digest sobre as movimentações persistidas até through inclusive, após normalização da importação. Não calcular pelo ZIP bruto. Cada saldo traz symbol, day igual a through e balance. Cada pagamento traz id único, day, symbol e netBrl. Usar datas ISO e cobrir toda a janela de pagamentos. Guardar como <sha256>.json em montagem privada separada e somente leitura. Configurar TWR_PRIVATE_DIR absoluto e TWR_PRIVATE_SHA256. Não registrar titular, saldos ou conteúdo em logs ou Git.

Validar os dois arquivos com os carregadores antes de ativar a revisão. Após reconciliação autenticada conferir returns.primaryManagement.series igual a dailyTwr, method igual a daily_twr, comparisonMethod igual a modified_dietz_monthly, sinais investidor10_balance e investidor10_payments no período, versão e corte. Sem manifesto correspondente, o cálculo continua com o livro da API e RDB pelo CDI. O manifesto precisa ser renovado quando o histórico coberto mudar. Para reverter, restaurar configuração anterior e reconciliar. Apenas trocar variáveis não reescreve revisões persistidas.

## Série integral gerencial sem RDB

A partir da reconciliação com esta versão, consultar consolidatedSummary.returns.managementScope no GET autenticado. Conferir scope igual a portfolio_ex_rdb, managementOnly verdadeiro e a revisão de returns. Relatórios anteriores podem não conter a série. Não repetir o POST se a resposta for incerta. Conferir os registros e reler a carteira primeiro.

Cada competência em months fornece returnPct, linkedPct, quality, linkedQuality, provisional, instruments, deferredRdb, estimates e blockers. Os campos commonPortfolioPct e commonCdiPct só são comparáveis na mesma janela. Usar a identificação “Integral estimada sem RDB” para a série completa estimada. Mostrar uso de custo e de pagamentos conhecidos. Não usar para apuração fiscal. A série parcial da raiz e o percentual observado continuam independentes.

Antes e depois do deploy, verificar os cinco hashes, o volume financeiro somente leitura, o modo recover e a escala a zero. Após reconciliação, conferir os meses consecutivos, a composição sem RDB, o encadeamento, a estabilidade por revisão, os movimentos preservados e a projeção no Firestore. A validação do cenário no emulador não substitui o teste na conta autorizada.

## Curva patrimonial e comparação

Após a reconciliação, verificar monthlyHistory por competência. O fechamento observado tem prioridade. Havendo capital e saldo diário válido na mesma revisão, dailyTwr.months[].closingBalanceBrl supre a lacuna. Os valores são gerenciais e podem incluir preços estimados. O IPCA mensal vem de HistoricalMonthlyIpcaPct e exclui as competências parciais.

Na reprodução local da revisão 9, o teste preservou maio de 2020, recuperou 81 saldos e manteve TWR e Dietz em 82 meses com a mesma base. Suíte .NET com 326 aprovações. Após o deploy, verificar a leitura persistida dos 82 pontos e investigar o KPI parcial separado do saldo gerencial.
