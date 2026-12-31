import test from 'node:test';
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { createHash } from 'node:crypto';
import { createIdentityServer } from './server.mjs';

const clientId='PlayDockTestClient', clientSecret='test-secret';
const verifier='a'.repeat(43), challenge=createHash('sha256').update(verifier).digest('base64url');
const start={clientId, challenge, port:56002};

async function fixture(t, scope='') {
  let calls=0;
  async function upstream(url,options) {
    calls++;
    assert.equal(options.redirect, 'error');
    if (url==='https://github.com/login/oauth/access_token') {
      assert.equal(options.body.get('client_secret'), clientSecret);
      assert.equal(options.body.get('code_verifier'), verifier);
      assert.equal(options.body.get('redirect_uri'), 'http://127.0.0.1:56002/callback');
      assert.equal(options.body.get('code'), 'sample-code');
      return Response.json({access_token:'test-only', scope, token_type:'bearer'});
    }
    assert.equal(url,'https://api.github.com/user');
    assert.equal(options.headers.Authorization,'Bearer test-only');
    return Response.json({id:245, login:'Player', avatar_url:'https://avatars.githubusercontent.com/u/245?v=4', email:'ignored@example.org'});
  }
  const server=createIdentityServer({clientId, clientSecret, upstream});
  server.listen(0,'127.0.0.1');
  await once(server,'listening');
  t.after(()=>server.close());
  const url='http://127.0.0.1:'+server.address().port;
  async function post(path,data) {
    return fetch(url+path,{method:'POST',body:JSON.stringify(data),headers:{'Content-Type':'application/json'}});
  }
  return {post, calls:()=>calls};
}

test('one-use authorization tied to the local client, returning public fields only',async t=>{
  const {post,calls}=await fixture(t);
  const {state}=await (await post('/start', start)).json();
  assert.match(state,/^[\w-]{43}$/);
  const req={state,verifier,code:'sample-code'};
  const response=await post('/complete', req);
  assert.equal(response.headers.get('cache-control'),'no-store');
  assert.deepEqual(await response.json(), {state,id:245,login:'Player',avatarUrl:'https://avatars.githubusercontent.com/u/245?v=4'});
  assert.equal((await post('/complete', req)).ok,false);
  assert.equal(calls(),2);
});

test('bad client ID, bad port, unknown state, bad PKCE proof never reach GitHub',async t=>{
  const {post,calls}=await fixture(t);
  assert.equal((await post('/start',{...start,clientId:'other'})).ok,false);
  assert.equal((await post('/start',{...start,port:'56002/evil'})).ok,false);
  assert.equal((await post('/complete',{state:'x'.repeat(43),verifier,code:'sample-code'})).ok,false);
  const {state}=await (await post('/start', start)).json();
  assert.equal((await post('/complete',{state,verifier:'b'.repeat(43),code:'sample-code'})).ok,false);
  assert.equal(calls(),0);
});

test('reject inherited permissions before requesting user data',async t=>{
  const {post,calls}=await fixture(t,'user,repo');
  const {state}=await (await post('/start', start)).json();
  const response=await post('/complete',{state,verifier,code:'sample-code'});
  assert.equal(response.ok,false);
  assert.equal(calls(),1);
  assert.doesNotMatch(await response.text(),/test-only|test-secret/);
});
