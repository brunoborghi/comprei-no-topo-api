'use strict';
const {readFileSync} = require('node:fs');
const {join} = require('node:path');
const test = require('node:test');
const {initializeTestEnvironment,assertFails,assertSucceeds} = require('@firebase/rules-unit-testing');
const {setLogLevel,doc,collection,getDoc,getDocs,setDoc,deleteDoc,updateDoc,where,limit,query,serverTimestamp}=require('firebase/firestore');
setLogLevel('silent');
const stamp = () => ({createdAt:serverTimestamp(),updatedAt:serverTimestamp()});
async function environment(name) {
  const rules = name==='named' ? require('./render.cjs').render('a@example.test,b@example.test')
    : readFileSync(join(__dirname,'api.rules'),'utf8');
  const env = await initializeTestEnvironment({projectId:'demo-cnt-'+name,
    firestore:{host:'127.0.0.1',port:18583,rules}});
  const auth = (id,verified=true)=>env.authenticatedContext(id,{
    email:id.toLowerCase()+'@example.test', email_verified:verified
  }).firestore();
  return {env,a:auth('A'),b:auth('B'),outside:auth('C'),unverified:auth('A',false),guest:env.unauthenticatedContext().firestore()};
}

test('banco da API nega leitura e escrita pelo SDK',async()=>{
  const {env,a,guest}=await environment('api');
  try {
    for(const client of [a,guest]) for(const key of ['users/A','users/A/transactions/1','users/A/assets/1',
      'users/A/customProducts/1','users/A/corporateEventOverrides/1','users/A/operations/1','users/A/consolidated/revision','oauthCodes/id','taskRuns/id']) {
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
      'operations','imports','taxInputs','consolidated','portfolioBackups']) {
      const path='users/A/'+name+'/id';
      await env.withSecurityRulesDisabled(async ctx => {
        await setDoc(doc(ctx.firestore(),path),name==='customProducts'?product:{ownerId:'A'});
      });
      for(const client of [a,b]){
        await assertFails(getDoc(doc(client,path)));
        await assertFails(getDocs(query(collection(client,'users/A/'+name),where('ownerId','==','A'),limit(1))));
        await assertFails(updateDoc(doc(client,path),{notes:'x',updatedAt:serverTimestamp()}));
        await assertFails(deleteDoc(doc(client,path)));
      }
      await assertFails(setDoc(doc(a,'users/A/'+name+'/other'),{ownerId:'A'}));
    }
    await assertFails(setDoc(doc(a,'market/shared'),{ownerId:'A'}));
  }finally{await env.cleanup();}
});
