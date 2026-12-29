'use strict';
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const root = path.resolve(__dirname, '../..');
const baseline = path.join(__dirname, 'baseline.json');
function sources(dir, suffix) {
  return fs.readdirSync(path.join(root, dir), {recursive:true})
    .map(s=>dir+'/'+s.replaceAll('\\','/'))
    .filter(s=>s.endsWith(suffix) && !/\/(bin|obj|build|\.dart_tool)\//.test(s))
    .sort().map(file=>[file, fs.readFileSync(path.join(root,file),'utf8')]);
}

function scan(files) {
  const findings = new Set();
  for (const [file,source] of files) {
    const layer = file.split('/')[1].replace('CompreiNoTopo.','');
    function rule(name,re) {
      for (const match of source.matchAll(re)) findings.add(name+' | '+file+' | '+match[0].trim());
    }
    if (file.includes('/Endpoints/'))
      rule('endpoint',/\bCompreiNoTopo\.Infrastructure(?:\.\w+)*/g);
    if (layer==='Domain' || layer==='Application') {
      rule('adapters',/\b(?:Google\.Cloud|Microsoft\.AspNetCore|Microsoft\.EntityFrameworkCore|Npgsql|CompreiNoTopo\.(?:Infrastructure|Api))\b/g);
      rule('process',/\b(?:Environment\.GetEnvironmentVariable|File\.(?:Read\w*|Open\w*|Write\w*|Exists))\b/g);
    }
    if (layer==='Domain') {
      rule('clock',/\b(?:DateTimeOffset|DateTime)\.(?:Now|UtcNow|Today)\b/g);
      rule('outward',/\bCompreiNoTopo\.Application\b/g);
    }
  }
  return [...findings].sort();
}
assert.equal(scan([['src/CompreiNoTopo.Domain/Rule.cs','using CompreiNoTopo.Infrastructure;']]).length,1);
assert.deepEqual(scan([['src/CompreiNoTopo.Api/Endpoints/A.cs',
  'using Alias = global::CompreiNoTopo.Infrastructure.Auth.OAuthPkceService;']]),
  ['endpoint | src/CompreiNoTopo.Api/Endpoints/A.cs | CompreiNoTopo.Infrastructure.Auth.OAuthPkceService']);
assert.deepEqual(JSON.parse(fs.readFileSync(baseline,'utf8')),[],'A referência precisa permanecer vazia');
function operatingRules(file,source){
  if(file.startsWith('src/CompreiNoTopo.Api/') && file!=='src/CompreiNoTopo.Api/Extensions/ServiceCollectionExtensions.cs'){
    assert.doesNotMatch(source,/\bGoogle\s*\.\s*Cloud\s*\.\s*Firestore\b/,file);
    if(file.includes('/Extensions/'))assert.match(source,/\b(?:IServiceCollection|IEndpointRouteBuilder|WebApplication)\s+\w+/,file);
  }
  if(/\/(?:MarketProxyService|DadosDeMercadoService|PortfolioUseCases|.*UseCase|ConsolidationContextHelper)(?:\.\w+)?\.cs$/.test(file))
    assert.doesNotMatch(source,/\b\w+\s*\.\s*Result\b/,file);
  if(!file.endsWith('/Caching/BoundedCache.cs'))assert.doesNotMatch(source,/\b_?cache\s*\.\s*Set\s*\(/i,file);
  // Leitura abortada dentro da transação não é repetida pelo SDK. O ponto único repete e traduz o erro.
  if(!file.endsWith('/Persistence/Firestore/ContendedTransactions.cs'))
    assert.doesNotMatch(source,/\.\s*RunTransactionAsync\b/,file+' deve usar RunContendedAsync');
  for(const factory of source.matchAll(/\.GetOrCreate(?:Async)?\s*\([\s\S]*?=>\s*\{([^}]*)/g))
    assert.match(factory[1],/\.SetSize\s*\(/,file);
}
for(const example of ['using Db=global::Google.Cloud.Firestore.FirestoreDb;', 'cache.Set(k,v);','cache.GetOrCreateAsync(k, e=>{return 0;});'])
  assert.throws(()=>operatingRules('src/CompreiNoTopo.Api/Test.cs',example));
assert.throws(()=>operatingRules('src/CompreiNoTopo.Infrastructure/Jobs/A.cs','await db.RunTransactionAsync(tx=>x);'));
assert.throws(()=>operatingRules('src/CompreiNoTopo.Infrastructure/Market/MarketProxyService.Catalog.cs','catalog.Result'));
function hostRules(di,host){
  assert.match(di,/AddMemoryCache\([^;]*\bSizeLimit\s*=\s*[1-9]/);
  assert.match(di,/\.AddStandardResilienceHandler\s*\(/);
  const registrations=di.split(/\.AddHttpClient(?:<[^>]+>)?\s*\(/).slice(1);
  assert.ok(registrations.length>0);
  for(const registration of registrations){
    // A second registration may append the job lease handler to an existing client.
    if(/^\s*name\)\.AddHttpMessageHandler<JobProviderHandler>\(\);/.test(registration))continue;
    const chain=registration.split(/(?<=\);)\s*(?:\n\s*(?:services\.|return )|$)/)[0];
    assert.match(chain,/\.AddUpstreamResilience\(\d+\)/,'HttpClient sem política de resiliência');
  }
  assert.match(di,/\.AddHealthChecks\(/);
  assert.match(di,/\.AddProblemDetails\(/);
  assert.match(di,/\.AddExceptionHandler<SafeExceptionHandler>/);
  assert.match(host,/\.UseExceptionHandler\(/);
  assert.match(host,/\.UseForwardedHeaders\(/);
}
const files = sources('src','.cs');
const hostFiles=new Map(files);
const diSource=hostFiles.get('src/CompreiNoTopo.Api/Extensions/ServiceCollectionExtensions.cs');
const appSource=hostFiles.get('src/CompreiNoTopo.Api/Program.cs');
hostRules(diSource,appSource);
assert.throws(()=>hostRules(diSource+'\nservices.AddHttpClient("forgotten");',appSource));
assert.throws(()=>hostRules(diSource.replace('SizeLimit','Other'),appSource));
assert.ok(files.some(([p])=>p.includes('/CompreiNoTopo.Domain/')));

function checkFinancialBoundary(file,source) {
  if(file.includes('/Persistence/Firestore/') || file.endsWith('/Extensions/ServiceCollectionExtensions.cs')) return;
  assert.doesNotMatch(source,/\b(?:IPortfolioRepository|FirestorePortfolioRepository)\b/,
    file+' deve depender somente da porta financeira necessária');
  if(file.includes('CompreiNoTopo.Api/'))
    assert.doesNotMatch(source,/\.Collection\s*\(\s*"users"\s*\)/,
      file+' deve obter a carteira pela porta da aplicação');
}
assert.throws(()=>checkFinancialBoundary('src/CompreiNoTopo.Api/Endpoints/A.cs','FirestorePortfolioRepository repo'));
assert.throws(()=>checkFinancialBoundary('src/CompreiNoTopo.Api/Extensions/Worker.cs','db.Collection("users")'));
for(const [file,source] of files) checkFinancialBoundary(file,source);

for(const [file,source] of files) operatingRules(file,source);
const current = scan(files);
assert.deepEqual(current.filter(x=>x.startsWith('endpoint | ')), [],
  'Endpoints devem consumir portas da aplicação, sem referência direta à infraestrutura');

if(process.argv[2]==='--candidate'){
  console.log(JSON.stringify(current,null,2));
} else {
  const prior = new Set(JSON.parse(fs.readFileSync(baseline,'utf8')));
  const added = current.filter(x=>!prior.has(x));
  const removed = [...prior].filter(x=>!current.includes(x));
  console.log('Dependências monitoradas', current.length, 'novas', added.length, 'removidas',removed.length);
  for (const item of added) console.error('+',item);
  for (const item of removed) console.error('-',item);
  // Ratchet removals too: otherwise the same dependency could reappear on the next PR.
  if(added.length || removed.length) process.exitCode=1;
}

// The same reviewed artifact is consumed in both checkouts, including isolated CI runs.
const snapshot = fs.readFileSync(path.join(root,'tests/CompreiNoTopo.Tests/contracts.runtime.json'),'utf8').replace(/\r\n/g,'\n');
const digest = require('node:crypto').createHash('sha256').update(snapshot).digest('hex');
assert.equal(digest,fs.readFileSync(path.join(__dirname,'runtime.sha256'),'utf8').trim(),
  'Capture a API novamente e revise o contrato nos dois projetos');

// A project reference creates a dependency even before any type is imported.
const allowed = {
  Domain: [], Application: ['Domain'], Infrastructure: ['Application','Domain'],
  Api: ['Application','Infrastructure']
};
function projectReferences(file, xml) {
  const project = file.split('/')[1].replace('CompreiNoTopo.','');
  assert.ok(Object.hasOwn(allowed,project), 'Projeto sem classificação: '+file);
  for (const tag of xml.matchAll(/<ProjectReference\b[^>]*>/gi)) {
    const include = tag[0].match(/\bInclude\s*=\s*["']([^"']+)["']/i)?.[1];
    if (!include) throw new Error('Referência sem caminho auditável: '+file);
    const target = path.posix.normalize(path.posix.join(path.posix.dirname(file),include.replaceAll('\\','/')));
    assert.ok(allowed[project].some(name => target === 'src/CompreiNoTopo.'+name+'/CompreiNoTopo.'+name+'.csproj'),
      file+' -> '+target);
  }
}
assert.throws(()=>projectReferences('src/CompreiNoTopo.Domain/test.csproj','<ProjectReference Include="../CompreiNoTopo.Api/CompreiNoTopo.Api.csproj" />'));
for (const [file,xml] of sources('src','.csproj')) projectReferences(file,xml);
