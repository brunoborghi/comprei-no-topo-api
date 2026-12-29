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
  return {env,a:auth('A'),b:auth('B'),outside:auth('C'),unverified:auth('A',false),guest:env.unauthenticatedContext().firestore()};
}

test('banco da API nega leitura e escrita pelo SDK',async()=>{
  const {env,a,b,guest}=await environment('api');
  try {
    for(const client of [a,b,guest]) for(const key of ['users/A','users/A/transactions/1','users/A/assets/1',
      'users/A/customProducts/1','users/A/corporateEventOverrides/1','users/A/operations/1','users/A/consolidated/revision',
      'users/A/planQuotes/1','users/A/planMigrations/1','oauthCodes/id','taskRuns/id']) {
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
    const optional = {textScale:200,highContrast:true,reduceMotion:true,
      cerradoNotes:Object.fromEntries(Array.from({length:500},(_,i)=>['N'+i,1])),
      watchlistIds:Array(100).fill('A'),compareTickers:Array(8).fill('A')};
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
      {highContrast:false},{reduceMotion:false},{cerradoNotes:{TEST3:7}}]) {
      await assertSucceeds(updateDoc(user,{...change,updatedAt:serverTimestamp()}));
      const data = (await getDoc(user)).data();
      for(const [key,value] of Object.entries(change)) assert.deepEqual(data[key],value);
    }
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
