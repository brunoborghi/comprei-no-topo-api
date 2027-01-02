'use strict';
const {readFileSync} = require('node:fs');
const {join} = require('node:path');
const test = require('node:test');
const assert = require('node:assert/strict');
const {initializeTestEnvironment,assertFails,assertSucceeds} = require('@firebase/rules-unit-testing');
const {setLogLevel,doc,collection,getDoc,getDocs,setDoc,deleteDoc,updateDoc,deleteField,
  where,limit,query,serverTimestamp,FieldPath,Timestamp}=require('firebase/firestore');
setLogLevel('silent');
const stamp = () => ({createdAt:serverTimestamp(),updatedAt:serverTimestamp()});
async function environment(name,project=name,adjust=rules=>rules) {
  const rules = name==='named' ? require('./render.cjs').render('a@example.test,b@example.test')
    : readFileSync(join(__dirname,'api.rules'),'utf8');
  const env = await initializeTestEnvironment({projectId:'demo-cnt-'+project,
    firestore:{host:'127.0.0.1',port:18583,rules:adjust(rules)}});
  const auth = (id,verified=true)=>env.authenticatedContext(id,{
    email:id.toLowerCase()+'@example.test', email_verified:verified
  }).firestore();
  return {env,a:auth('A'),b:auth('B'),outside:auth('C'),platform:auth('D'),unverified:auth('A',false),guest:env.unauthenticatedContext().firestore()};
}

test('banco da API nega leitura e escrita pelo SDK',async()=>{
  const {env,a,b,guest}=await environment('api');
  try {
    for(const client of [a,b,guest]) for(const key of ['users/A','users/A/transactions/1','users/A/assets/1',
      'users/A/customProducts/1','users/A/corporateEventOverrides/1','users/A/operations/1','users/A/consolidated/revision',
      'users/A/planQuotes/1','users/A/planMigrations/1','oauthCodes/id','taskRuns/id','system/config','system/config/revisions/1','system/access']) {
      await assertFails(getDoc(doc(client,key)));
      await assertFails(setDoc(doc(client,key),{ownerId:'A'}));
    }
  }finally{await env.cleanup();}
});

test('banco nomeado exige conta permitida, titular e campos válidos',async()=>{
  const {env,a,b,guest,outside,unverified}=await environment('named');
  try {
    const profile = {ownerId:'A',email:'a@example.test',displayName:'Teste',initials:'T',theme:'dark',
      density:'compacta',startMasked:true,...stamp()};
    const user = doc(a,'users/A');
    await assertSucceeds(getDoc(user));
    await assertFails(setDoc(user,{...profile,role:'admin'}));
    await assertFails(setDoc(user,{...profile,email:'b@example.test'}));
    await assertSucceeds(setDoc(user,profile));
    for(const client of [b,guest,outside,unverified]){
      await assertFails(getDoc(doc(client,'users/A')));
      await assertFails(setDoc(doc(client,'users/A'),profile));
    }
    await assertFails(getDoc(doc(outside,'users/C')));
    await env.withSecurityRulesDisabled(async context => {
      await setDoc(doc(context.firestore(),'users/B'),{...profile,ownerId:'A'});
    });
    await assertFails(getDoc(doc(b,'users/B')));
    await assertFails(getDocs(collection(a,'users')));
    await assertSucceeds(updateDoc(user,{theme:'light',updatedAt:serverTimestamp()}));
    await assertFails(updateDoc(user,{ownerId:'B',updatedAt:serverTimestamp()}));
    await assertFails(updateDoc(user,{classTargets:{fii:100},updatedAt:serverTimestamp()}));
    // A regra confere só o valor: outro tipo nunca é igual a um dos aceitos.
    for(const change of [...[1,null,true,['dark'],{dark:true},'Dark',''].map(theme=>({theme})),
      ...[1,null,true,['compacta'],{compacta:true},'media',''].map(density=>({density})),
      ...['100',null,true,[100],{100:true},101].map(textScale=>({textScale})),
      ...['true',1,null,[true],{on:true}].flatMap(value=>[{highContrast:value},{reduceMotion:value}]),
      ...[1,null,['A'],{A:true}].map(ownerId=>({ownerId}))]) {
      await assertFails(updateDoc(user,{...change,updatedAt:serverTimestamp()}));
      await assertFails(setDoc(doc(b,'users/B'),{...profile,ownerId:'B',email:'b@example.test',...change}));
    }
    await assertFails(deleteDoc(user));
    await env.withSecurityRulesDisabled(async ctx => {
      await updateDoc(doc(ctx.firestore(),'users/A'),{classTargets:{fii:100}});
    });
    await assertFails(getDoc(user));
    await assertFails(updateDoc(user,{theme:'dark',updatedAt:serverTimestamp()}));
    await env.withSecurityRulesDisabled(async ctx => {
      await setDoc(doc(ctx.firestore(),'users/A'),profile);
    });
    await assertSucceeds(getDoc(user));
    const alerts = collection(a,'users/A/priceAlerts');
    const alert = {ownerId:'A',ticker:'TEST3',ruleType:'above_price',targetValue:20,
      active:true,note:'',...stamp()};
    await assertFails(setDoc(doc(alerts,'bad'),{...alert,ownerId:'B'}));
    await assertFails(setDoc(doc(alerts,'bad'),{...alert,targetValue:-1}));
    await assertSucceeds(setDoc(doc(alerts,'ok'),alert));
    await assertSucceeds(updateDoc(doc(alerts,'ok'),{targetValue:30,updatedAt:serverTimestamp()}));
    await assertFails(deleteDoc(doc(b,'users/A/priceAlerts/ok')));
    await assertFails(getDocs(query(alerts,where('ownerId','==','A'))));
    await assertFails(getDocs(query(alerts,where('ownerId','==','A'),limit(101))));
    await assertSucceeds(getDocs(query(alerts,where('ownerId','==','A'),limit(100))));
    await assertSucceeds(deleteDoc(doc(alerts,'ok')));
    const product = {ownerId:'A',code:'FI01',name:'Fundo',category:'Fundo',institution:'Banco',
      curveType:'prefixado',rateValue:10,notes:'',taxRegime:'IR',...stamp()};
    await assertFails(setDoc(doc(a,'users/A/customProducts/new'),product));
    for (const name of ['transactions','assets','customProducts','corporateEventOverrides',
      'operations','imports','taxInputs','consolidated','portfolioBackups',
      'planQuotes','planMigrations']) {
      const path='users/A/'+name+'/id';
      await env.withSecurityRulesDisabled(async ctx => {
        await setDoc(doc(ctx.firestore(),path),name==='customProducts'?product:{ownerId:'A'});
      });
      for(const client of [a,b,guest,outside,unverified]){
        await assertFails(getDoc(doc(client,path)));
        await assertFails(getDocs(query(collection(client,'users/A/'+name),where('ownerId','==','A'),limit(1))));
        await assertFails(updateDoc(doc(client,path),{notes:'x',updatedAt:serverTimestamp()}));
        await assertFails(deleteDoc(doc(client,path)));
        await assertFails(setDoc(doc(client,'users/A/'+name+'/other'),{ownerId:'A'}));
      }
    }
    await assertFails(setDoc(doc(a,'market/shared'),{ownerId:'A'}));
    // Configuração, histórico e listas de acesso: só a API lê e grava, mesmo para quem administra.
    for(const path of ['system/config','system/config/revisions/1','system/access']) {
      await env.withSecurityRulesDisabled(ctx => setDoc(doc(ctx.firestore(),path),{ownerId:'A',revision:1}));
      for(const client of [a,b,guest,outside,unverified]){
        await assertFails(getDoc(doc(client,path)));
        await assertFails(setDoc(doc(client,path),{ownerId:'A'}));
        await assertFails(updateDoc(doc(client,path),{revision:2}));
        await assertFails(deleteDoc(doc(client,path)));
      }
    }
    await assertFails(getDocs(query(collection(a,'system'),limit(1))));
    await assertFails(getDocs(query(collection(a,'system/config/revisions'),limit(1))));
  }finally{await env.cleanup();}
});

// Travessia: journey.incomeSteps e journey.closings em /users/{uid}.
const steps = n => Array.from({length:n},(_,i)=>({id:'s'+(i+1),label:'Conta '+(i+1),monthlyBrl:250.5}));
const monthKey = (offset,now=new Date()) =>
  new Date(Date.UTC(now.getUTCFullYear(),now.getUTCMonth()-offset,1)).toISOString().slice(0,7);
const closing = (extra={}) => ({closedAt:serverTimestamp(),balanced:true,maxGapPp:3.2,darf:'paid',
  magic:['MXRF11','KNCR11'],...extra});
// Meses anteriores à janela, com o conteúdo que o servidor já teria gravado.
const history = (n,first=4,extra={}) => Object.fromEntries(Array.from({length:n},(_,i)=>
  [monthKey(first+i),closing({closedAt:Timestamp.fromMillis(1700000000000),...extra})]));

// Organização das telas: layout em /users/{uid}. Chaves de superfície com 48 caracteres, o tamanho do limite.
const surfaceKey = i => 's'.repeat(45)+String(i).padStart(3,'0');
const surfaces = (n,value={o:['grade'],h:[]}) => Object.fromEntries(Array.from({length:n},(_,i)=>[surfaceKey(i),value]));
const navItems = n => Array.from({length:n},(_,i)=>'destino-'+String.fromCharCode(97+i));
const largestLayout = () => ({v:1,phone:surfaces(64),large:surfaces(64),
  nav:{order:navItems(16).map(item=>item.padEnd(32,'x')),bar:navItems(4).map(item=>item.padEnd(32,'x'))}});

async function journeyEnvironment(project,adjust) {
  const context = await environment('named',project,adjust);
  await context.env.clearFirestore();
  const user = doc(context.a,'users/A');
  const profile = {ownerId:'A',email:'a@example.test',displayName:'Teste',initials:'T',theme:'dark',
    density:'compacta',startMasked:true};
  return {...context,user,profile,
    seed:(data={}) => context.env.withSecurityRulesDisabled(ctx =>
      setDoc(doc(ctx.firestore(),'users/A'),{...profile,...stamp(),...data})),
    write:(...pairs) => updateDoc(user,'updatedAt',serverTimestamp(),...pairs),
    close:(key,value=closing()) => updateDoc(user,'updatedAt',serverTimestamp(),
      new FieldPath('journey','closings',key),value),
    journey:async()=>(await getDoc(user)).data().journey};
}

test('Travessia: o titular grava somente degraus válidos',async()=>{
  const {env,a,b,guest,outside,unverified,user,profile,seed,write,journey}=await journeyEnvironment('steps');
  try {
    await assertFails(setDoc(user,{...profile,...stamp(),journey:{incomeSteps:steps(1)}}));
    await assertFails(setDoc(user,{...profile,...stamp(),journey:{}}));
    await seed();
    // Sem valor anterior, nulo também não pode passar por ausente.
    for(const value of ['texto',[],null,{incomeSteps:null},{incomeSteps:{}},{incomeSteps:'texto'},{closings:null},{closings:[]}])
      await assertFails(write('journey',value));
    for(const n of [1,12,0]) {
      await assertSucceeds(write('journey.incomeSteps',steps(n)));
      assert.deepEqual((await journey()).incomeSteps,steps(n));
    }
    const limits = {id:'x'.repeat(24),label:'x'.repeat(40),monthlyBrl:1000000000};
    await assertSucceeds(write('journey',{incomeSteps:[limits]}));
    await assertFails(write('journey.incomeSteps',steps(13)));
    const invalid = [{label:'x'.repeat(41)},{label:''},{label:1},{id:''},{id:'x'.repeat(25)},{id:1},
      {monthlyBrl:0},{monthlyBrl:-1},{monthlyBrl:'250'},{monthlyBrl:NaN},{monthlyBrl:Infinity},
      {monthlyBrl:1000000001},{monthlyBrl:null},{monthlyBrl:true},{monthlyBrl:[1]},{monthlyBrl:Timestamp.now()},
      {id:null},{id:['s1']},{label:null},{label:['Conta']},{note:'extra'}];
    for(const change of invalid) await assertFails(write('journey.incomeSteps',[{...steps(1)[0],...change}]));
    for(const key of ['id','label','monthlyBrl']) {
      const {[key]:_,...partial}=steps(1)[0];
      await assertFails(write('journey.incomeSteps',[partial]));
    }
    // A regra confere em pares. Um erro de índice deixaria passar uma posição em algum tamanho.
    for(let n=1;n<=12;n++) {
      await assertSucceeds(write('journey.incomeSteps',steps(n).toReversed()));
      for(let i=0;i<n;i++) {
        const list=steps(n);
        list[i]={...list[i],monthlyBrl:0};
        await assertFails(write('journey.incomeSteps',list));
      }
    }
    await assertSucceeds(write('journey',{incomeSteps:[limits]}));
    for(const value of ['texto',{0:steps(1)[0]},null,[null],['texto']])
      await assertFails(write('journey.incomeSteps',value));
    for(const value of ['texto',[],null,{other:1},{incomeSteps:steps(1),other:1}])
      await assertFails(write('journey',value));
    await assertFails(write('journey.incomeSteps',steps(1),'displayName','Outro'));
    await assertFails(write('journey.incomeSteps',steps(1),'classTargets',{fii:100}));
    await assertFails(updateDoc(user,{'journey.incomeSteps':steps(1)}));
    assert.deepEqual(await journey(),{incomeSteps:[limits]});
    for(const client of [b,guest,outside,unverified]) {
      await assertFails(getDoc(doc(client,'users/A')));
      await assertFails(updateDoc(doc(client,'users/A'),{'journey.incomeSteps':steps(1),updatedAt:serverTimestamp()}));
    }
    await assertSucceeds(getDoc(doc(a,'users/A')));
  }finally{await env.cleanup();}
});

test('Travessia: o titular fecha um mês recente com conteúdo válido',async()=>{
  const {env,b,guest,outside,unverified,seed,write,close,journey}=await journeyEnvironment('closing');
  try {
    const month = monthKey(1);
    const accepted = [closing(),{closedAt:serverTimestamp()},
      closing({balanced:null,maxGapPp:null,darf:null}),closing({balanced:false,maxGapPp:0,magic:[]}),
      closing({maxGapPp:100}),closing({magic:Array(60).fill('A'.repeat(20))}),closing({magic:['BRK.B','X-1']}),
      ...['paid','due','below','none'].map(darf=>closing({darf}))];
    for(const value of accepted) {
      await seed();
      await assertSucceeds(close(month,value));
      const {closedAt,...saved}=(await journey()).closings[month];
      const {closedAt:_,...sent}=value;
      assert.ok(closedAt instanceof Timestamp);
      assert.deepEqual(saved,sent);
    }
    for(const offset of [0,1,2,3]) {
      await seed();
      await assertSucceeds(close(monthKey(offset)));
    }
    await seed();
    for(const key of [monthKey(-1),monthKey(4),monthKey(12),'2026-1','2026-13','texto'])
      await assertFails(close(key));
    const invalid = [{closedAt:Timestamp.now()},{closedAt:Timestamp.fromMillis(0)},{closedAt:null},{closedAt:'hoje'},
      {balanced:'sim'},{balanced:1},{darf:'other'},{darf:true},{maxGapPp:-0.1},{maxGapPp:100.1},{maxGapPp:'3'},
      {maxGapPp:NaN},{magic:Array(61).fill('A')},{magic:Array(60).fill('A'.repeat(21))},{magic:['A\n']},{magic:'MXRF11'},
      {magic:null},{magic:{0:'MXRF11'}},{magic:['mxrf11']},{magic:['MXRF11','KNCr11']},{magic:['A B']},{magic:['A\nB']},{magic:['A,B']},
      {extra:1}];
    for(const change of invalid) await assertFails(close(month,closing(change)));
    const {closedAt:_,...undated}=closing();
    await assertFails(close(month,undated));
    for(const value of [null,'texto',[]]) await assertFails(close(month,value));
    for(const value of ['texto',[],null,1]) await assertFails(write('journey.closings',value));
    await assertFails(write('journey.closings',{[monthKey(1)]:closing(),[monthKey(2)]:closing()}));
    await assertFails(write(new FieldPath('journey','closings',month),closing(),'displayName','Outro'));
    for(const client of [b,guest,outside,unverified]) {
      await assertFails(getDoc(doc(client,'users/A')));
      await assertFails(updateDoc(doc(client,'users/A'),'updatedAt',serverTimestamp(),
        new FieldPath('journey','closings',month),closing()));
    }
    assert.equal(await journey(),undefined);
  }finally{await env.cleanup();}
});

test('Travessia: item de magic que não é texto recusa a gravação em qualquer posição',async()=>{
  const {env,seed,close}=await journeyEnvironment('magic');
  try {
    await seed();
    await assertSucceeds(close(monthKey(1),closing({magic:Array(60).fill('MXRF11')})));
    await seed();
    for(const item of [11,1.5,0,-1,NaN,Infinity,true,null,{A:'B'},{},['A'],[],Timestamp.fromMillis(0)]) {
      if(!Array.isArray(item)) for(const list of [[item],['MXRF11',item],[...Array(59).fill('A'),item]])
        await assertFails(close(monthKey(1),closing({magic:list})));
    }
    for(let i=0;i<60;i++) {
      const list=Array(60).fill('MXRF11');
      list[i]=11;
      await assertFails(close(monthKey(1),closing({magic:list})));
    }
  }finally{await env.cleanup();}
});

test('Travessia: mês fechado não muda, não some e só sai na poda',async()=>{
  const {env,user,seed,write,close,journey}=await journeyEnvironment('locked');
  try {
    const month = monthKey(1);
    const path = new FieldPath('journey','closings',month);
    await seed({journey:{incomeSteps:steps(2)}});
    await assertSucceeds(close(month));
    const before = await journey();
    await assertFails(close(month));
    await assertFails(write(new FieldPath('journey','closings',month,'darf'),'due'));
    await assertFails(write(new FieldPath('journey','closings',month,'extra'),1));
    // Todas as formas de apagar: o mês, o mapa, a chave e o campo inteiro.
    await assertFails(write(path,deleteField()));
    await assertFails(write('journey.closings',{}));
    await assertFails(write('journey.closings',deleteField()));
    await assertFails(write('journey',{incomeSteps:steps(2)}));
    await assertFails(write('journey',{}));
    await assertFails(write('journey',deleteField()));
    await assertFails(write('journey.closings',{[monthKey(2)]:closing()}));
    assert.deepEqual(await journey(),before);
    await assertSucceeds(close(monthKey(2)));

    const full = history(60);
    const [oldest,second] = Object.keys(full).sort();
    const field = key => new FieldPath('journey','closings',key);
    await seed({journey:{closings:history(59)}});
    await assertSucceeds(close(month));
    await seed({journey:{closings:history(59)}});
    await assertFails(write(field(month),closing(),field(Object.keys(history(59)).sort()[0]),deleteField()));
    await seed({journey:{closings:full}});
    await assertFails(close(month));
    await assertFails(write(field(oldest),deleteField()));
    await assertFails(write(field(month),closing(),field(oldest),deleteField(),field(second),deleteField()));
    await assertSucceeds(write(field(month),closing(),field(oldest),deleteField()));
    const {closings}=await journey();
    assert.deepEqual(Object.keys(closings).sort(),[...Object.keys(full).filter(k=>k!==oldest),month].sort());
    await assertSucceeds(updateDoc(user,{theme:'light',updatedAt:serverTimestamp()}));
  }finally{await env.cleanup();}
});

test('Travessia: degraus, fechamentos e preferências não se alteram entre si',async()=>{
  const {env,user,seed,write,close,journey}=await journeyEnvironment('together');
  try {
    // Maior documento permitido: também prova o limite de expressões por pedido.
    const longest = {magic:Array(60).fill('A'.repeat(20))};
    const largest = steps(12).map(step=>({...step,id:step.id.padEnd(24,'x'),label:step.label.padEnd(40,'x')}));
    const optional = {textScale:200,highContrast:true,reduceMotion:true,analyticsEnabled:true,analyticsNoticeSeen:false,
      cerradoNotes:Object.fromEntries(Array.from({length:500},(_,i)=>['N'+i,1])),
      watchlistIds:Array(100).fill('A'),compareTickers:Array(8).fill('A'),layout:largestLayout()};
    await seed({...optional,journey:{incomeSteps:largest,closings:history(60,4,longest)}});
    const oldest = monthKey(63);
    for(const offset of [3,2,1,0]) {
      const before = await journey();
      await assertSucceeds(write(new FieldPath('journey','closings',monthKey(offset)),closing(longest),
        new FieldPath('journey','closings',monthKey(63-(3-offset))),deleteField()));
      const after = await journey();
      assert.deepEqual(after.incomeSteps,before.incomeSteps);
      assert.equal(Object.keys(after.closings).length,60);
    }
    assert.equal((await journey()).closings[oldest],undefined);

    const before = await journey();
    await assertSucceeds(write('journey.incomeSteps',largest.toReversed()));
    assert.deepEqual((await journey()).closings,before.closings);
    const saved = await journey();
    for(const change of [{theme:'light'},{density:'confortavel'},{startMasked:false},{textScale:115},
      {highContrast:false},{reduceMotion:false},{analyticsEnabled:false},{analyticsNoticeSeen:true},
      {cerradoNotes:{TEST3:7}}]) {
      await assertSucceeds(updateDoc(user,{...change,updatedAt:serverTimestamp()}));
      const data = (await getDoc(user)).data();
      for(const [key,value] of Object.entries(change)) assert.deepEqual(data[key],value);
    }
    assert.deepEqual(await journey(),saved);
    await assertSucceeds(write('layout.v',1,new FieldPath('layout','large',surfaceKey(63)),{o:[],h:['grade']}));
    assert.deepEqual((await getDoc(user)).data().layout,
      {...largestLayout(),large:{...surfaces(64),[surfaceKey(63)]:{o:[],h:['grade']}}});
    assert.deepEqual(await journey(),saved);

    // Sem a outra chave, cada uma nasce sozinha.
    await seed();
    await assertSucceeds(close(monthKey(1)));
    assert.deepEqual(Object.keys(await journey()),['closings']);
    await assertSucceeds(write('journey.incomeSteps',steps(1)));
    assert.deepEqual(Object.keys((await journey()).closings),[monthKey(1)]);
    await seed();
    await assertSucceeds(write('journey.incomeSteps',steps(1)));
    await assertSucceeds(close(monthKey(1)));
    assert.deepEqual((await journey()).incomeSteps,steps(1));
    await assertSucceeds(write('journey.incomeSteps',deleteField()));
    assert.deepEqual(Object.keys(await journey()),['closings']);
  }finally{await env.cleanup();}
});

// O emulador usa o relógio da máquina. Só a origem do mês é trocada; a conta é a da regra.
test('Travessia: janela de quatro meses em cada mês e na virada do ano',async()=>{
  for(const [now,accepted] of [
    ['2027-01-01T00:00:00Z',['2027-01','2026-12','2026-11','2026-10']],
    ['2027-02-28T23:59:59Z',['2027-02','2027-01','2026-12','2026-11']],
    ['2027-03-31T12:00:00Z',['2027-03','2027-02','2027-01','2026-12']],
    ['2027-04-01T00:00:00Z',['2027-04','2027-03','2027-02','2027-01']],
    ['2026-10-31T12:00:00Z',['2026-10','2026-09','2026-08','2026-07']],
    ['2026-12-31T23:59:59Z',['2026-12','2026-11','2026-10','2026-09']]
  ]) {
    const source = 'function closingClock() {\n      return request.time;';
    const {env,seed,close}=await journeyEnvironment('window',rules => {
      const text = rules.replace(/\r\n/g,'\n');
      assert.equal(text.split(source).length,2,'relógio único da janela');
      return text.replace(source,source.replace('request.time',`timestamp.value(${Date.parse(now)})`));
    });
    try {
      const year = Number(now.slice(0,4));
      const keys = [year-1,year,year+1].flatMap(y=>Array.from({length:12},(_,i)=>y+'-'+String(i+1).padStart(2,'0')));
      for(const key of keys) {
        await seed();
        await (accepted.includes(key) ? assertSucceeds : assertFails)(close(key));
      }
      for(const key of [year+'-00',year+'-13',year+'-1',(year-1)+'-0',(year-1)+'-011']) {
        await seed();
        await assertFails(close(key));
      }
    }finally{await env.cleanup();}
  }
});

// Acompanhamento: priceAlerts com disparo, notices e devices em /users/{uid}.
async function followUpEnvironment(project) {
  const context = await journeyEnvironment(project);
  await context.seed();
  const clients = Object.fromEntries(['b','guest','outside','unverified'].map(k=>[k,context[k]]));
  return {...context,others:Object.values(clients),
    // Como o servidor grava: fora das regras.
    server:(path,data) => context.env.withSecurityRulesDisabled(ctx => setDoc(doc(ctx.firestore(),path),data)),
    // Ninguém além do titular chega ao documento, nem escrevendo o próprio ownerId.
    async sealed(name,data,change) {
      for(const client of Object.values(clients)) {
        const ref = doc(client,`users/A/${name}/one`);
        await assertFails(getDoc(ref));
        for(const owner of ['A','B'])
          await assertFails(getDocs(query(collection(client,'users/A/'+name),where('ownerId','==',owner),limit(1))));
        await assertFails(updateDoc(ref,change));
        await assertFails(deleteDoc(ref));
        for(const owner of ['A','B']) await assertFails(setDoc(doc(client,`users/A/${name}/other`),{...data,ownerId:owner}));
      }
    }};
}

test('alerta aceita as regras novas e só o servidor grava o disparo',async()=>{
  const {env,a,b,others,server,sealed}=await followUpEnvironment('alerts');
  try {
    const path = 'users/A/priceAlerts/one', ref = doc(a,path);
    const alert = {ownerId:'A',ticker:'TEST3',ruleType:'above_price',targetValue:40,active:true,note:'',...stamp()};
    for(const ruleType of ['below_price','above_price','below_bazin','below_graham','pvp_below','day_up_pct','day_down_pct','dividend_announced'])
      await assertSucceeds(setDoc(doc(a,'users/A/priceAlerts/'+ruleType),{...alert,ruleType,targetValue:ruleType==='dividend_announced'?0:5}));
    for(const ruleType of ['day_up','dividend','',null,1])
      await assertFails(setDoc(doc(a,'users/A/priceAlerts/other'),{...alert,ruleType}));
    for(const fired of [{lastFiredAt:serverTimestamp()},{firedValue:40.1},{lastFiredAt:null},{firedValue:null},{sentAt:serverTimestamp()}])
      await assertFails(setDoc(ref,{...alert,...fired}));
    await assertSucceeds(setDoc(ref,alert));
    for(const fired of [{lastFiredAt:serverTimestamp()},{firedValue:40.1}])
      await assertFails(updateDoc(ref,{...fired,updatedAt:serverTimestamp()}));

    // Depois do disparo o titular lê, reativa e edita, sem tocar no que o servidor gravou.
    const at = Timestamp.fromMillis(1700000000000);
    await server(path,{...alert,active:false,createdAt:at,updatedAt:at,lastFiredAt:at,firedValue:40.12});
    assert.equal((await assertSucceeds(getDoc(ref))).data().firedValue,40.12);
    for(const change of [{firedValue:1},{firedValue:deleteField()},{lastFiredAt:serverTimestamp()},{lastFiredAt:deleteField()}])
      await assertFails(updateDoc(ref,{...change,active:true,updatedAt:serverTimestamp()}));
    await assertSucceeds(updateDoc(ref,{active:true,updatedAt:serverTimestamp()}));
    await assertSucceeds(setDoc(ref,{...alert,createdAt:at,targetValue:42},{merge:true}));
    const kept = (await getDoc(ref)).data();
    assert.deepEqual([kept.targetValue,kept.firedValue,kept.lastFiredAt.toMillis()],[42,40.12,at.toMillis()]);
    await sealed('priceAlerts',alert,{active:false,updatedAt:serverTimestamp()});
    assert.equal(others.length,4);
    await assertFails(getDoc(doc(b,path)));
    await assertSucceeds(deleteDoc(ref));
  }finally{await env.cleanup();}
});

test('aviso é criado só pelo servidor, e o titular lê, marca como lido e apaga',async()=>{
  const {env,a,server,sealed}=await followUpEnvironment('notices');
  try {
    const at = Timestamp.fromMillis(1700000000000);
    const notice = {ownerId:'A',kind:'above_price',ticker:'TEST3',title:'TEST3 acima de R$ 40,00',body:'R$ 40,12 às 14:35.',
      price:40.12,tradedAt:at,alertId:'one',createdAt:at,readAt:null};
    const path = 'users/A/notices/one', ref = doc(a,path), notices = collection(a,'users/A/notices');
    await assertFails(setDoc(ref,notice));
    await assertFails(setDoc(ref,{...notice,createdAt:serverTimestamp()}));
    await assertSucceeds(getDoc(ref));
    await server(path,notice);
    assert.equal((await assertSucceeds(getDoc(ref))).data().price,40.12);
    await sealed('notices',notice,{readAt:serverTimestamp()});

    const mine = where('ownerId','==','A');
    await assertSucceeds(getDocs(query(notices,mine,limit(200))));
    await assertFails(getDocs(query(notices,mine,limit(201))));
    await assertFails(getDocs(query(notices,mine)));
    await assertFails(getDocs(query(notices,limit(10))));
    // A memória dos disparos é só do servidor.
    const receipt = 'users/A/alertReceipts/one';
    await server(receipt,{ownerId:'A',events:[],updatedAt:at});
    await assertFails(getDoc(doc(a,receipt)));
    await assertFails(setDoc(doc(a,receipt),{ownerId:'A',events:[]}));
    await assertFails(deleteDoc(doc(a,receipt)));

    for(const change of [{title:'outro'},{body:'outro'},{price:1},{ticker:'TEST4'},{kind:'x'},{alertId:'x'},{ownerId:'B'},
      {createdAt:serverTimestamp()},{tradedAt:serverTimestamp()},{extra:1}]) {
      await assertFails(updateDoc(ref,change));
      await assertFails(updateDoc(ref,{...change,readAt:serverTimestamp()}));
    }
    for(const readAt of [at,'agora',true,deleteField()]) await assertFails(updateDoc(ref,{readAt}));
    await assertSucceeds(updateDoc(ref,{readAt:serverTimestamp()}));
    // Sem readAt no documento, marcar como lido também vale.
    const {readAt,...unread} = notice;
    await server(path,unread);
    await assertSucceeds(updateDoc(ref,{readAt:serverTimestamp()}));
    await assertSucceeds(deleteDoc(ref));

    // Um aviso que o servidor gravasse com outro titular não aparece para ninguém.
    await server(path,{...notice,ownerId:'B'});
    await assertFails(getDoc(ref));
    await assertFails(updateDoc(ref,{readAt:serverTimestamp()}));
    await assertFails(deleteDoc(ref));
  }finally{await env.cleanup();}
});

test('aparelho é gerenciado só pelo titular',async()=>{
  const {env,a,b,server,sealed}=await followUpEnvironment('devices');
  try {
    const device = {ownerId:'A',token:'t'.repeat(163),platform:'android',updatedAt:serverTimestamp()};
    const ref = doc(a,'users/A/devices/one'), devices = collection(a,'users/A/devices');
    for(const bad of [{ownerId:'B'},{token:''},{token:'t'.repeat(4097)},{token:1},{platform:'windows'},{platform:null},
      {updatedAt:Timestamp.fromMillis(1700000000000)},{name:'meu aparelho'}])
      await assertFails(setDoc(ref,{...device,...bad}));
    for(const field of Object.keys(device)) {
      const {[field]:_,...partial} = device;
      await assertFails(setDoc(ref,partial));
    }
    for(const platform of ['android','ios','web']) await assertSucceeds(setDoc(doc(a,'users/A/devices/'+platform),{...device,platform}));
    await assertSucceeds(setDoc(ref,device));
    await sealed('devices',device,{token:'x',updatedAt:serverTimestamp()});
    await assertSucceeds(getDoc(ref));
    await assertSucceeds(updateDoc(ref,{token:'novo',updatedAt:serverTimestamp()}));
    await assertFails(updateDoc(ref,{token:'novo2'}));
    await assertFails(updateDoc(ref,{ownerId:'B',updatedAt:serverTimestamp()}));
    const mine = where('ownerId','==','A');
    await assertSucceeds(getDocs(query(devices,mine,limit(20))));
    await assertFails(getDocs(query(devices,mine,limit(21))));
    await assertFails(getDocs(query(devices,mine)));
    await assertSucceeds(deleteDoc(ref));
    // Sem o perfil do titular não há registro de aparelho.
    await assertFails(setDoc(doc(b,'users/B/devices/one'),{...device,ownerId:'B'}));
    await server('users/A/devices/one',{...device,ownerId:'B'});
    await assertFails(getDoc(ref));
    await assertFails(setDoc(ref,device));
  }finally{await env.cleanup();}
});

// Modo rua: safety/street e trustedNetworks em /users/{uid}. Hashes e apelidos sintéticos.
const hash = digit => digit.repeat(64);
const pendingNetwork = (extra={}) => ({pendingKind:'network',pendingNameHash:hash('a'),pendingPointHash:hash('b'),
  pendingLabel:'Rede nova',pendingAt:serverTimestamp(),...extra});
const pendingDisable = (extra={}) => ({pendingKind:'disable',pendingAt:serverTimestamp(),...extra});
const noPending = () => Object.fromEntries(['pendingKind','pendingNameHash','pendingPointHash','pendingLabel',
  'pendingNetworkId','pendingAt'].map(key=>[key,deleteField()]));

test('modo rua: a configuração é só do titular, com sal fixo e pedido pela hora do servidor',async()=>{
  const {env,a,b,others,server}=await followUpEnvironment('street');
  try {
    const old = Timestamp.fromMillis(1700000000000);
    const street = {ownerId:'A',enabled:true,salt:'0123456789abcdef'.repeat(2),updatedAt:serverTimestamp()};
    const path = 'users/A/safety/street', ref = doc(a,path);
    const change = data => updateDoc(ref,{updatedAt:serverTimestamp(),...data});
    const without = (data,key) => Object.fromEntries(Object.entries(data).filter(([name])=>name!==key));
    const badPending = [
      {pendingKind:'disable'},without(pendingNetwork(),'pendingAt'),{pendingAt:serverTimestamp()},
      pendingDisable({pendingAt:old}),pendingNetwork({pendingAt:old}),pendingDisable({pendingAt:'agora'}),
      pendingDisable({pendingAt:null}),pendingDisable({pendingKind:'enable'}),pendingDisable({pendingKind:null}),
      ...['pendingNameHash','pendingPointHash','pendingLabel'].map(key=>without(pendingNetwork(),key)),
      ...['pendingNameHash','pendingPointHash'].flatMap(key=>[hash('a').slice(1),hash('a')+'a',hash('A'),hash('g'),
        hash('a')+'\n','',null,1].map(value=>pendingNetwork({[key]:value}))),
      ...['','x'.repeat(41),null,1].map(pendingLabel=>pendingNetwork({pendingLabel})),
      ...['','com espaço','a/b','n'.repeat(129),null,1].map(pendingNetworkId=>pendingNetwork({pendingNetworkId})),
      ...Object.entries({pendingNameHash:hash('a'),pendingPointHash:hash('b'),pendingLabel:'Rede',pendingNetworkId:'one'})
        .flatMap(([key,value])=>[{[key]:value},pendingDisable({[key]:value})])];

    await assertSucceeds(getDoc(ref));
    for(const bad of [{ownerId:'B'},{enabled:'true'},{enabled:null},{updatedAt:old},{ssid:'x'},{createdAt:serverTimestamp()},
      ...['',street.salt.slice(1),street.salt+'0',street.salt.toUpperCase(),'g'.repeat(32),street.salt+'\n',null,1].map(salt=>({salt})),
      ...badPending]) await assertFails(setDoc(ref,{...street,...bad}));
    for(const key of Object.keys(street)) await assertFails(setDoc(ref,without(street,key)));
    for(const id of ['other','Street','streets']) {
      await assertFails(setDoc(doc(a,'users/A/safety/'+id),street));
      await assertFails(getDoc(doc(a,'users/A/safety/'+id)));
    }
    for(const client of others) await assertFails(setDoc(doc(client,path),street));
    // Sem o perfil do titular não há configuração.
    await assertFails(setDoc(doc(b,'users/B/safety/street'),{...street,ownerId:'B'}));

    // Cada forma aceita também nasce na criação.
    for(const pending of [{},pendingDisable(),pendingNetwork(),pendingNetwork({pendingNetworkId:'one'}),
      pendingNetwork({pendingLabel:'x'}),pendingNetwork({pendingLabel:'x'.repeat(40)})]) {
      await env.withSecurityRulesDisabled(ctx => deleteDoc(doc(ctx.firestore(),path)));
      await assertSucceeds(setDoc(ref,{...street,...pending}));
    }
    assert.equal((await assertSucceeds(getDoc(ref))).data().enabled,true);
    await assertFails(getDocs(query(collection(a,'users/A/safety'),where('ownerId','==','A'),limit(1))));

    await server(path,street);
    for(const bad of [{salt:'f'.repeat(32)},{salt:deleteField()},{ownerId:'B'},{enabled:1},{ssid:'x'},{updatedAt:old},
      ...badPending]) await assertFails(change(bad));
    await assertSucceeds(change({enabled:false}));
    await assertSucceeds(change({enabled:true}));

    // Pedido mantido: a hora fica a mesma. Pedido novo ou trocado: a hora é a do servidor.
    for(const [pending,swaps] of [
      [pendingDisable({pendingAt:old}),[{pendingKind:'network',pendingNameHash:hash('a'),pendingPointHash:hash('b'),pendingLabel:'Rede'}]],
      [pendingNetwork({pendingAt:old}),[{pendingNameHash:hash('c')},{pendingPointHash:hash('c')},{pendingLabel:'Outra'},{pendingNetworkId:'one'}]],
      [pendingNetwork({pendingAt:old,pendingNetworkId:'one'}),[{pendingNetworkId:'two'},{pendingNetworkId:deleteField()}]]]) {
      await server(path,{...street,...pending});
      await assertSucceeds(change({enabled:false}));
      assert.ok((await getDoc(ref)).data().pendingAt.isEqual(old));
      await assertFails(change({pendingAt:Timestamp.fromMillis(1700000000001)}));
      await assertFails(change({pendingAt:deleteField()}));
      for(const swap of swaps) {
        await server(path,{...street,...pending});
        await assertFails(change(swap));
        await assertSucceeds(change({...swap,pendingAt:serverTimestamp()}));
      }
      // Pedir de novo a mesma coisa recomeça a contagem.
      await server(path,{...street,...pending});
      await assertSucceeds(change({pendingAt:serverTimestamp()}));
      await assertSucceeds(change(noPending()));
      assert.equal((await getDoc(ref)).data().pendingAt,undefined);
    }

    await server(path,street);
    for(const client of others) {
      const other = doc(client,path);
      await assertFails(getDoc(other));
      await assertFails(updateDoc(other,{enabled:false,updatedAt:serverTimestamp()}));
      await assertFails(deleteDoc(other));
      await assertFails(getDocs(query(collection(client,'users/A/safety'),limit(1))));
    }
    await assertFails(deleteDoc(ref));

    await server(path,{...street,ownerId:'B'});
    await assertFails(getDoc(ref));
    await assertFails(change({ownerId:'A'}));
    await server(path,street);
    await env.withSecurityRulesDisabled(ctx => deleteDoc(doc(ctx.firestore(),'users/A')));
    await assertFails(change({enabled:false}));
  }finally{await env.cleanup();}
});

test('modo rua: as redes seguras são só do titular, com até 12 pontos',async()=>{
  const {a,others,server,sealed,env}=await followUpEnvironment('networks');
  try {
    const old = Timestamp.fromMillis(1700000000000);
    const network = {ownerId:'A',label:'Rede um',nameHash:hash('a'),points:[hash('b')],...stamp()};
    const path = 'users/A/trustedNetworks/one', ref = doc(a,path), networks = collection(a,'users/A/trustedNetworks');
    const points = n => Array.from({length:n},(_,i)=>hash(i.toString(16)));
    const bad = [{ownerId:'B'},{ssid:'x'},{updatedAt:old},{createdAt:old},
      ...['','x'.repeat(41),null,1].map(label=>({label})),
      ...['',hash('a').slice(1),hash('a')+'a',hash('A'),hash('g'),hash('a')+'\n',null,1].map(nameHash=>({nameHash})),
      ...[[],points(13),hash('b'),{0:hash('b')},null].map(value=>({points:value}))];
    for(const value of bad) await assertFails(setDoc(ref,{...network,...value}));
    for(const key of Object.keys(network)) {
      const {[key]:_,...partial} = network;
      await assertFails(setDoc(ref,partial));
    }
    await assertFails(setDoc(doc(a,'users/A/trustedNetworks/com espaço'),network));
    for(const client of others) await assertFails(setDoc(doc(client,path),network));
    for(const value of [{},{label:'x'},{label:'x'.repeat(40)},{points:points(12)}]) {
      await assertSucceeds(setDoc(ref,{...network,...value}));
      await assertSucceeds(deleteDoc(ref));
    }

    await assertSucceeds(getDoc(ref));
    await server(path,{...network,createdAt:old});
    await sealed('trustedNetworks',network,{label:'Outra',updatedAt:serverTimestamp()});
    assert.equal((await assertSucceeds(getDoc(ref))).data().label,'Rede um');
    const change = data => updateDoc(ref,{updatedAt:serverTimestamp(),...data});
    for(const value of [...bad.filter(item=>!('createdAt' in item)),{createdAt:serverTimestamp()},
      {createdAt:Timestamp.fromMillis(1700000000001)},{createdAt:deleteField()}]) await assertFails(change(value));
    await assertSucceeds(change({label:'Outra'}));
    await assertSucceeds(change({points:points(12)}));
    assert.ok((await getDoc(ref)).data().createdAt.isEqual(old));

    const mine = where('ownerId','==','A');
    for(const count of [1,10]) {
      await assertSucceeds(getDocs(query(networks,limit(count))));
      await assertSucceeds(getDocs(query(networks,mine,limit(count))));
    }
    await assertFails(getDocs(query(networks,limit(11))));
    await assertFails(getDocs(query(networks)));
    await assertFails(getDocs(query(networks,mine)));
    await assertSucceeds(deleteDoc(ref));

    await server(path,{...network,ownerId:'B'});
    await assertFails(getDoc(ref));
    await assertFails(change({ownerId:'A'}));
    await assertFails(deleteDoc(ref));
  }finally{await env.cleanup();}
});

test('modo rua: cada ponto de uma rede segura pode ter um nome',async()=>{
  const {a,server,env}=await followUpEnvironment('point-labels');
  try {
    const old = Timestamp.fromMillis(1700000000000);
    const points = Array.from({length:12},(_,i)=>hash(i.toString(16)));
    const names = (list,name='Ponto') => Object.fromEntries(list.map(point=>[point,name]));
    const network = {ownerId:'A',label:'Rede um',nameHash:hash('a'),points,...stamp()};
    const path = 'users/A/trustedNetworks/one', ref = doc(a,path);
    const change = data => updateDoc(ref,{updatedAt:serverTimestamp(),...data});
    const good = [{},names(points.slice(0,1)),names(points,'x'.repeat(40))];
    const bad = [names([hash('c')]),names([...points,hash('c')]),names(['x']),
      ...['Ponto',1,true,null,[],[points[0]]]].map(pointLabels=>({pointLabels}));
    bad.push({pointLabels:names(points),pointNames:{}});

    // Sem o campo, a rede continua válida na criação e na atualização.
    await assertSucceeds(setDoc(ref,network));
    await assertSucceeds(change({label:'Outra'}));
    await assertSucceeds(deleteDoc(ref));
    for(const pointLabels of good) {
      await assertSucceeds(setDoc(ref,{...network,pointLabels}));
      await assertSucceeds(deleteDoc(ref));
    }
    for(const value of bad) await assertFails(setDoc(ref,{...network,...value}));

    await server(path,{...network,createdAt:old});
    for(const value of bad) await assertFails(change(value));
    for(const pointLabels of good) await assertSucceeds(change({pointLabels}));
    // Os doze pontos têm nome: tirar um ponto exige tirar o nome dele na mesma gravação.
    await assertFails(change({points:points.slice(1)}));
    await assertSucceeds(change({points:points.slice(1),[`pointLabels.${points[0]}`]:deleteField()}));
    const saved = (await getDoc(ref)).data();
    assert.deepEqual(Object.keys(saved.pointLabels).sort(),points.slice(1).sort());
    assert.ok(saved.createdAt.isEqual(old));
    await assertFails(change({[`pointLabels.${points[0]}`]:'Ponto'}));
    await assertSucceeds(change({pointLabels:deleteField()}));
  }finally{await env.cleanup();}
});

// Lista de acesso da plataforma: a API grava uma cópia de system/access neste banco.
const access = (env,data) => env.withSecurityRulesDisabled(ctx => {
  const ref = doc(ctx.firestore(),'system/access');
  return data ? setDoc(ref,data) : deleteDoc(ref);
});

test('quem está na cópia da lista da plataforma usa os próprios dados, e só eles',async()=>{
  const {env,a,outside,platform,guest,seed}=await journeyEnvironment('platform');
  try {
    await seed();
    const own = doc(platform,'users/D');
    const profile = {ownerId:'D',email:'d@example.test',displayName:'Teste',initials:'T',theme:'dark',
      density:'compacta',startMasked:true,...stamp()};
    // Sem o documento, vale só a lista do deploy.
    await assertFails(getDoc(own));
    await assertFails(setDoc(own,profile));
    await assertSucceeds(getDoc(doc(a,'users/A')));

    await access(env,{revision:1,allowed:['d@example.test','x@example.test']});
    await assertSucceeds(getDoc(own));
    await assertSucceeds(setDoc(own,profile));
    await assertSucceeds(updateDoc(own,{theme:'light',updatedAt:serverTimestamp()}));
    const alerts = collection(platform,'users/D/priceAlerts');
    await assertSucceeds(setDoc(doc(alerts,'one'),{ownerId:'D',ticker:'PETR4',ruleType:'above_price',targetValue:20,
      active:true,note:'',...stamp()}));
    await assertSucceeds(getDocs(query(alerts,where('ownerId','==','D'),limit(100))));
    await assertSucceeds(deleteDoc(doc(alerts,'one')));
    // O e-mail do token é comparado em minúsculas, como a API grava.
    const token = (email,verified) => env.authenticatedContext('D',{email,email_verified:verified}).firestore();
    await assertSucceeds(getDoc(doc(token('D@Example.TEST',true),'users/D')));

    // O que já era restrito continua.
    await assertFails(getDoc(doc(token('d@example.test',false),'users/D')));
    await assertFails(getDoc(doc(env.authenticatedContext('D',{email:'d@example.test'}).firestore(),'users/D')));
    await assertFails(getDoc(doc(env.authenticatedContext('D',{email_verified:true}).firestore(),'users/D')));
    await assertFails(getDoc(doc(platform,'users/A')));
    await assertFails(updateDoc(doc(platform,'users/A'),{theme:'light',updatedAt:serverTimestamp()}));
    await assertFails(getDoc(doc(a,'users/D')));
    await assertFails(getDoc(doc(outside,'users/C')));
    await assertFails(setDoc(own,{...profile,role:'admin'}));
    await assertFails(getDoc(doc(platform,'users/D/transactions/1')));
    for(const client of [a,platform,outside,guest]) for(const path of ['system/access','system/config','system/config/revisions/1']) {
      await assertFails(getDoc(doc(client,path)));
      await assertFails(setDoc(doc(client,path),{revision:2,allowed:['c@example.test']}));
      await assertFails(deleteDoc(doc(client,path)));
    }
    await assertFails(updateDoc(doc(platform,'system/access'),{allowed:['c@example.test','d@example.test']}));

    // Removido, perde o acesso no pedido seguinte. A lista do deploy não depende da cópia.
    await access(env,{revision:2,allowed:['x@example.test']});
    await assertFails(getDoc(own));
    await assertFails(updateDoc(own,{theme:'dark',updatedAt:serverTimestamp()}));
    for(const odd of [{revision:3},{allowed:null},{allowed:'d@example.test'},{allowed:{other:true}},{allowed:[]},
      {allowed:[' d@example.test']},{admins:['d@example.test']},{}]) {
      await access(env,odd);
      await assertFails(getDoc(own));
      await assertSucceeds(getDoc(doc(a,'users/A')));
    }
    await access(env,null);
    await assertFails(getDoc(own));
    await assertSucceeds(getDoc(doc(a,'users/A')));
  }finally{await env.cleanup();}
});

test('a lista da plataforma cheia não passa do limite de expressões na maior gravação do perfil',async()=>{
  const {env,platform,server}=await followUpEnvironment('platform-limit');
  try {
    await access(env,{revision:1,allowed:[...Array.from({length:49},(_,i)=>`n${i}@example.test`),'d@example.test']});
    const largest = steps(12).map(step=>({...step,id:step.id.padEnd(24,'x'),label:step.label.padEnd(40,'x')}));
    const longest = {magic:Array(60).fill('A'.repeat(20))};
    await server('users/D',{ownerId:'D',email:'d@example.test',displayName:'Teste',initials:'T',theme:'dark',
      density:'compacta',startMasked:true,textScale:200,highContrast:true,reduceMotion:true,
      analyticsEnabled:false,analyticsNoticeSeen:true,
      cerradoNotes:Object.fromEntries(Array.from({length:500},(_,i)=>['N'+i,1])),
      watchlistIds:Array(100).fill('A'),compareTickers:Array(8).fill('A'),layout:largestLayout(),
      journey:{incomeSteps:largest,closings:history(60,4,longest)},...stamp()});
    const user = doc(platform,'users/D');
    await assertSucceeds(updateDoc(user,{'journey.incomeSteps':largest.toReversed(),updatedAt:serverTimestamp()}));
    await assertSucceeds(updateDoc(user,'updatedAt',serverTimestamp(),
      new FieldPath('journey','closings',monthKey(3)),closing(longest),
      new FieldPath('journey','closings',monthKey(63)),deleteField()));
    await assertSucceeds(updateDoc(user,'updatedAt',serverTimestamp(),'layout.v',1,
      new FieldPath('layout','large',surfaceKey(63)),{o:[],h:['grade']}));
  }finally{await env.cleanup();}
});

test('organização das telas: o titular grava só layout na forma aceita',async()=>{
  const {env,a,b,guest,outside,unverified,user,profile,seed,write}=await journeyEnvironment('layout');
  const layout = async()=>(await getDoc(user)).data().layout;
  const full = {v:1,
    phone:{'visao-geral--business':{o:['monthly-income'],h:['health']}},
    large:{'risco.risk':{o:['grade'],h:[],s:{grade:'half'},a:[]}},
    nav:{order:['visao-geral','proventos'],bar:['visao-geral','ativos','proventos','mercado']}};
  try {
    await assertFails(setDoc(user,{...profile,...stamp(),layout:full}));
    await assertFails(setDoc(user,{...profile,...stamp(),layout:{v:1}}));
    await seed();
    await assertSucceeds(getDoc(user));
    await assertSucceeds(write('theme','light'));
    assert.equal(await layout(),undefined);

    // Uma superfície por vez, a partir do perfil sem o campo. Os demais campos ficam como estavam.
    const {updatedAt:_,...before} = (await getDoc(user)).data();
    await assertSucceeds(write('layout.v',1,new FieldPath('layout','large','risco.risk'),full.large['risco.risk']));
    const {updatedAt:__,layout:saved,...after} = (await getDoc(user)).data();
    assert.deepEqual(saved,{v:1,large:full.large});
    assert.deepEqual(after,before);

    const accepted = [full,{v:1},{v:99},{v:1,phone:{},large:{},nav:{}},{v:1,phone:surfaces(64)},{v:1,large:surfaces(64)},
      {v:1,nav:{order:[]}},{v:1,nav:{order:navItems(16)}},{v:1,nav:{bar:navItems(4)}},largestLayout()];
    for(const value of accepted) {
      await assertSucceeds(write('layout',value));
      assert.deepEqual(await layout(),value);
    }

    await assertSucceeds(write('layout',full));
    const {v,...unversioned} = full;
    const forms = ['phone','large'].flatMap(form => [
      surfaces(65),[],['grade'],'texto',null,1,
      ...['Risco','risco risk','risco/risk','risco_risk','risco,risk','risco\n','ação'].map(key=>({[key]:{o:[]}})),
      {valida:{},Invalida:{}},Object.fromEntries(Object.entries(surfaces(64)).map(([key,value])=>[key+'x',value]))
    ].map(value=>({v:1,[form]:value})));
    const navs = [[],'texto',null,{other:[]},{order:[],other:[]},
      ...[navItems(17),'texto',null,{0:'ativos'},['ativos',1],[1],[null],['Ativos'],['a b'],['a,b'],['a.b'],
        ['x'.repeat(529)]].map(order=>({order})),
      ...[[],navItems(3),navItems(5),[...navItems(3),1],[1,2,3,4],[...navItems(3),null],[...navItems(2),'a,b'],
        [...navItems(3),'Ativos'],'abcd',null,{0:'a',1:'b',2:'c',3:'d'},[...navItems(3),'x'.repeat(133)]].map(bar=>({bar}))
    ].map(nav=>({v:1,nav}));
    const invalid = ['texto',[],null,1,{},unversioned,
      ...['1',0,100,-1,1.5,null,true].map(version=>({...full,v:version})),
      {...full,tablet:{}},...forms,...navs];
    for(const value of invalid) await assertFails(write('layout',value));
    for(const key of ['Risco','risco risk','risco/risk'])
      await assertFails(write('layout.v',1,new FieldPath('layout','large',key),{o:[]}));
    await assertFails(write('layout.v',deleteField()));
    await assertFails(write('layout',{v:1},'displayName','Outro'));
    await assertFails(updateDoc(user,{layout:{v:1}}));
    assert.deepEqual(await layout(),full);

    for(const client of [b,guest,outside,unverified]) {
      const ref = doc(client,'users/A');
      await assertFails(getDoc(ref));
      await assertFails(updateDoc(ref,{layout:{v:1},updatedAt:serverTimestamp()}));
      await assertFails(updateDoc(ref,{layout:deleteField(),updatedAt:serverTimestamp()}));
    }
    assert.deepEqual(await layout(),full);

    // Restaurar tudo.
    await assertSucceeds(write('layout',deleteField()));
    assert.equal(await layout(),undefined);

    // O campo só é validado quando muda: um valor antigo inválido não prende o perfil.
    await seed({layout:{tablet:'texto'}});
    await assertSucceeds(write('theme','light'));
    await assertFails(write('layout.v',1));
    assert.deepEqual(await layout(),{tablet:'texto'});
    await assertSucceeds(write('layout',{v:1}));
    assert.ok((await getDoc(doc(a,'users/A'))).exists());
  }finally{await env.cleanup();}
});

test('perfil: ownerId é sempre o da conta que grava e o do caminho',async()=>{
  const {env,b,user,profile,seed}=await journeyEnvironment('owner');
  const mine = {ownerId:'B',email:'b@example.test'};
  try {
    // Criação: só o ownerId muda em relação ao perfil aceito no fim do teste.
    for(const ownerId of ['B','a',''])
      await assertFails(setDoc(user,{...profile,...stamp(),ownerId}));
    // No caminho de outra conta, nem com os próprios dados nem com os dela.
    for(const change of [mine,{ownerId:'B'},{email:mine.email},{}])
      await assertFails(setDoc(doc(b,'users/A'),{...profile,...stamp(),...change}));
    await assertSucceeds(setDoc(user,{...profile,...stamp()}));

    for(const ownerId of ['B','a',''])
      await assertFails(updateDoc(user,{ownerId,updatedAt:serverTimestamp()}));
    for(const change of [mine,{ownerId:'B'},{theme:'light'}])
      await assertFails(updateDoc(doc(b,'users/A'),{...change,updatedAt:serverTimestamp()}));

    // ownerId já divergente no banco e mantido na gravação: nenhum dos dois titulares atualiza.
    await seed(mine);
    await assertFails(updateDoc(doc(b,'users/A'),{theme:'light',updatedAt:serverTimestamp()}));
    await seed({ownerId:'B'});
    await assertFails(updateDoc(user,{theme:'light',updatedAt:serverTimestamp()}));
    await seed();
    await assertSucceeds(updateDoc(user,{theme:'light',updatedAt:serverTimestamp()}));
    await assertSucceeds(setDoc(doc(b,'users/B'),{...profile,...mine,...stamp()}));
  }finally{await env.cleanup();}
});

test('medição de produto: o titular grava analyticsEnabled e analyticsNoticeSeen só como booleano',async()=>{
  const {env,b,guest,outside,unverified,user,profile,seed,write}=await journeyEnvironment('analytics');
  const fields = ['analyticsEnabled','analyticsNoticeSeen'];
  try {
    // Perfil sem os campos: criação, leitura e atualização seguem aceitas, e nada é preenchido.
    await assertSucceeds(setDoc(user,{...profile,...stamp()}));
    await assertSucceeds(write('theme','light'));
    const {updatedAt:_,...before} = (await getDoc(user)).data();
    for(const field of fields) assert.equal(before[field],undefined);

    for(const field of fields) {
      for(const value of [true,false]) {
        await assertSucceeds(write(field,value));
        const {updatedAt:__,...after} = (await getDoc(user)).data();
        assert.deepEqual(after,{...before,[field]:value});
      }
      for(const value of ['true','',0,1,1.5,null,[],[true],{},{on:true},Timestamp.now()]) {
        await assertFails(write(field,value));
        await assertFails(setDoc(doc(b,'users/B'),{...profile,ownerId:'B',email:'b@example.test',...stamp(),[field]:value}));
      }
      await assertFails(write(field,true,'displayName','Outro'));
      await assertFails(updateDoc(user,{[field]:true}));
      for(const client of [b,guest,outside,unverified])
        await assertFails(updateDoc(doc(client,'users/A'),{[field]:true,updatedAt:serverTimestamp()}));
      assert.equal((await getDoc(user)).data()[field],false);
      await assertSucceeds(write(field,deleteField()));
      assert.equal((await getDoc(user)).data()[field],undefined);
    }

    await assertSucceeds(write('analyticsEnabled',false,'analyticsNoticeSeen',true));
    await assertSucceeds(write('theme','dark'));
    await assertFails(write('analyticsOther',true));
    await assertSucceeds(setDoc(doc(b,'users/B'),{...profile,ownerId:'B',email:'b@example.test',...stamp(),
      analyticsEnabled:true,analyticsNoticeSeen:false}));
    await seed({analyticsEnabled:false});
    await assertSucceeds(write('analyticsNoticeSeen',true));
    assert.equal((await getDoc(user)).data().analyticsEnabled,false);
  }finally{await env.cleanup();}
});
