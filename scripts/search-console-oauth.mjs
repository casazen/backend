// Node.js 20+. Run locally. Never upload the Google JSON or the resulting values.
import { readFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { randomBytes, createHash } from 'node:crypto';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

const scope = 'https://www.googleapis.com/auth/webmasters.readonly';
const random = () => randomBytes(32).toString('base64url');
const safe = value => String(value).replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');

export async function start(client, send = fetch) {
  if (!client?.client_id?.endsWith?.('.apps.googleusercontent.com') || !client.client_secret)
    throw Error('desktop');
  const state = random(), verifier = random(), nonce = random();
  const server = createServer();
  await new Promise((ok, fail) => server.once('error', fail).listen(0, '127.0.0.1', ok));
  const host = '127.0.0.1:' + server.address().port;
  const redirect = 'http://' + host + '/';
  const params = new URLSearchParams({
    client_id: client.client_id, redirect_uri: redirect, response_type: 'code', scope, state,
    prompt: 'consent select_account', access_type: 'offline', code_challenge_method: 'S256',
    code_challenge: createHash('sha256').update(verifier).digest('base64url')
  });
  const url = 'https://accounts.google.com/o/oauth2/v2/auth?' + params;
  let used = false;
  const stop = setTimeout(() => server.close(), 600000);
  server.on('close', () => clearTimeout(stop));
  server.on('request', async (req, res) => {
    res.setHeader('Cache-Control', 'no-store');
    res.setHeader('Referrer-Policy', 'no-referrer');
    res.setHeader('Content-Security-Policy', "default-src 'none'; frame-ancestors 'none'; script-src 'nonce-" + nonce + "'");
    res.setHeader('Content-Type', 'text/html; charset=utf-8');
    const page = (status, html) => { res.writeHead(status); res.end('<meta charset="utf-8"><title>CasaZen</title><script nonce="' + nonce + '">history.replaceState(null,"","/")</script>' + html); };
    if (used || req.method !== 'GET' || req.headers.host !== host || !req.url.startsWith('/?'))
      return page(404, 'Richiesta non valida.');
    const query = new URLSearchParams(req.url.slice(2));
    if (query.get('state') !== state) return page(403, 'Sessione non valida.');
    used = true;
    res.once('finish', () => server.close());
    let stage = 'Consenso Google annullato o scaduto';
    try {
      const code = query.get('code');
      if (!code || query.has('error')) throw Error();
      const request = async (endpoint, options) => {
        const response = await send(endpoint, { ...options, redirect: 'error', signal: AbortSignal.timeout(20000) });
        if (!response.ok) {
          const info = await response.json().catch(() => null);
          const disabled = info?.error?.details?.some?.(item => item.reason === 'SERVICE_DISABLED')
            || info?.error?.errors?.some?.(item => item.reason === 'accessNotConfigured');
          const http = response.status;
          const hint = disabled ? 'API Search Console disattivata nel progetto del client. Abilitala e attendi alcuni minuti.'
            : http === 403 ? 'Accesso negato. Verifica utente, proprietà di dominio e quota in Search Console.'
            : http === 401 ? 'Credenziali rifiutate da Google.'
            : http === 429 ? 'Quota esaurita. Riprova più tardi.'
            : http === 404 ? 'Risorsa non trovata.' : 'Richiesta rifiutata da Google.';
          stage += ' · HTTP ' + http + ' · ' + hint;
          throw Error();
        }
        return response.json();
      };
      const token = async values => request('https://oauth2.googleapis.com/token', {
        method: 'POST', body: new URLSearchParams({ client_id: client.client_id, client_secret: client.client_secret, ...values })
      });
      stage = 'Consenso non valido. Usa un client desktop dedicato alla sola lettura di Search Console';
      const first = await token({ grant_type: 'authorization_code', code, code_verifier: verifier, redirect_uri: redirect });
      if (first.scope !== scope || !first.refresh_token) throw Error();
      stage = 'Rinnovo non riuscito o permessi diversi dalla sola lettura';
      const renewed = await token({ grant_type: 'refresh_token', refresh_token: first.refresh_token });
      if (renewed.scope !== scope || renewed.token_type !== 'Bearer' || !renewed.access_token || !(renewed.expires_in > 60)) throw Error();
      const headers = { Authorization: 'Bearer ' + renewed.access_token, 'Content-Type': 'application/json' };
      const property = 'sc-domain:casazen.space';
      stage = 'Verifica API Search Console e accesso alla proprietà casazen.space';
      const base = 'https://www.googleapis.com/webmasters/v3/sites/' + encodeURIComponent(property);
      const sites = await request('https://www.googleapis.com/webmasters/v3/sites', { headers });
      const site = sites.siteEntry?.find(entry => entry.siteUrl === property);
      if (!site) {
        stage = sites.siteEntry?.some(entry => /^https?:\/\/(www\.)?casazen\.space\//i.test(entry.siteUrl))
          ? 'Accesso solo al prefisso URL. Aggiungi questo utente alla proprietà di dominio casazen.space'
          : 'La proprietà casazen.space manca per questo account. Seleziona un altro account o aggiungilo in Search Console';
        throw Error();
      }
      stage = 'Proprietà presente ma utente non verificato o senza permessi';
      if (site.siteUrl !== property || !['siteOwner','siteFullUser','siteRestrictedUser'].includes(site.permissionLevel)) throw Error();
      stage = 'Lettura del rendimento non riuscita';
      const day = n => new Date(Date.now() - n * 86400000).toISOString().slice(0,10);
      const analytics = await request(base + '/searchAnalytics/query', {
        method: 'POST', headers, body: JSON.stringify({ startDate: day(30), endDate: day(3) })
      });
      stage = 'Ispezione della homepage non riuscita. Controlla autorizzazioni e quota';
      const inspection = await request('https://searchconsole.googleapis.com/v1/urlInspection/index:inspect', {
        method: 'POST', headers, body: JSON.stringify({ siteUrl: property, inspectionUrl: 'https://www.casazen.space/' })
      });
      if (!inspection.inspectionResult?.indexStatusResult) throw Error();
      const values = { OAuthClientId: client.client_id, OAuthClientSecret: client.client_secret, OAuthRefreshToken: first.refresh_token };
      const result = 'Test Google superati. Rinnovo, proprietà, rendimento e ispezione home verificati. ' +
        (analytics.rows?.length ? 'Impressioni negli ultimi 28 giorni con tre giorni di ritardo: ' + Number(analytics.rows[0].impressions) : 'Nessuna riga di rendimento nel periodo.');
      console.log(result);
      page(200, '<h1>CasaZen · Google Search Console</h1><p>' + result +
        '</p><p>Copia ogni valore in Railway → backend → Variables. Mantieni il deploy in sospeso. Chiudi questa scheda e svuota gli appunti al termine.</p>' +
        Object.entries(values).map(([name,value]) => '<p><code>Seo__SearchConsole__' + name +
          '</code> <button>Copia valore</button><span hidden>' + safe(value) + '</span></p>').join('') +
        '<script nonce="' + nonce + '">document.querySelectorAll("button").forEach(b=>b.onclick=async()=>{try{await navigator.clipboard.writeText(b.nextElementSibling.textContent);b.textContent="Copiato"}catch{b.textContent="Abilita accesso agli appunti"}})</script>');
    } catch {
      console.error(stage);
      page(400, '<h1>' + safe(stage) + '</h1><p>Riavvia lo script dopo la correzione.</p>');
    }
  });
  return { server, url };
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  try {
    const { installed } = JSON.parse(await readFile(process.argv[2], 'utf8'));
    const { url } = await start(installed);
    console.log('Apri questo link nel browser dello stesso computer entro 10 minuti. Non condividerlo.\n' + url);
  } catch {
    console.error('Usa Node 20 o successivo e il JSON del client desktop. Esempio: node search-console-oauth.mjs "client.json"');
    process.exitCode = 1;
  }
}
