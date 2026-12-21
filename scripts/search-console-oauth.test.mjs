import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { start } from './search-console-oauth.mjs';

const client = {client_id:'example.apps.googleusercontent.com',client_secret:'fixture'};
const scope = 'https://www.googleapis.com/auth/webmasters.readonly';
test('rejects web client JSON', async () => assert.rejects(start(undefined)));
for (const mode of ['ok','denied','extra-scope','failed-renewal','wrong-property','disabled','prefix','inspection-denied']) {
  test(mode, async t => {
    const calls = [];
    const mock = async (url, opts) => {
      calls.push(url);
      assert.equal(opts.redirect,'error');
      if (calls.length === 1) {
        assert.equal(createHash('sha256').update(opts.body.get('code_verifier')).digest('base64url'), params.get('code_challenge'));
        return Response.json({scope:mode==='extra-scope'?scope+' email':scope,refresh_token:'test-refresh'});
      }
      if (calls.length === 2) return Response.json({scope,access_token:'test-access',token_type:'Bearer',expires_in:3600},{status:mode==='failed-renewal'?400:200});
      assert.equal(opts.headers.Authorization,'Bearer test-access');
      if (calls.length === 3 && mode==='disabled') return Response.json({error:{message:'confidential',details:[{reason:'SERVICE_DISABLED'}]}},{status:403});
      if (calls.length === 3) return Response.json({siteEntry:[{siteUrl:mode==='wrong-property'?'wrong':mode==='prefix'?'https://www.casazen.space/':'sc-domain:casazen.space',permissionLevel:'siteOwner'}]});
      if (calls.length === 4) return Response.json({});
      return Response.json({inspectionResult:{indexStatusResult:{verdict:'PASS'}}},{status:mode==='inspection-denied'?403:200});
    };
    const {server,url} = await start(client,mock);
    t.after(()=>server.close());
    const params = new URL(url).searchParams;
    assert.equal(params.get('scope'),scope);
    const local = params.get('redirect_uri');
    assert.equal((await fetch(local+'?state=bad')).status,403);
    assert.equal(calls.length,0);
    const response = await fetch(local+'?state='+params.get('state')+(mode==='denied'?'&error=access_denied':'&code=ok'));
    assert.equal(response.status,mode==='ok'?200:400);
    assert.equal(response.headers.get('cache-control'),'no-store');
    const body = await response.text();
    assert.equal(body.includes('test-refresh'),mode==='ok');
    assert.equal(body.includes('test-access'),false);
    assert.equal(body.includes('confidential'),false);
    assert.ok(body.includes('history.replaceState'));
    if (mode==='disabled') assert.match(body,/HTTP 403 · API Search Console disattivata/);
    if (mode==='prefix') assert.match(body,/solo al prefisso/);
    assert.equal(calls.length,{'ok':5,'denied':0,'extra-scope':1,'failed-renewal':2,'wrong-property':3,disabled:3,prefix:3,'inspection-denied':5}[mode]);
  });
}
