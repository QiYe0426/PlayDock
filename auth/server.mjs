import { createServer } from 'node:http';
import { createHash, randomBytes } from 'node:crypto';
import { pathToFileURL } from 'node:url';

const proof = value => typeof value==='string' && /^[A-Za-z0-9_-]{43}$/.test(value);
const timeout = 5 * 60 * 1000;

// The service does not retain a GitHub token or grant a PlayDock session.
// Its sole output is the public profile from the authenticated /user request.
export function createIdentityServer({clientId,clientSecret,upstream=fetch}) {
  if (!/^[a-zA-Z0-9_-]{8,64}$/.test(clientId || '') || !clientSecret)
    throw new Error('Set PLAYDOCK_GITHUB_CLIENT_ID and PLAYDOCK_GITHUB_CLIENT_SECRET on the server.');
  const pending=new Map();

  async function profile(code,verifier,port) {
    const grant=await upstream('https://github.com/login/oauth/access_token',{
      method:'POST',redirect:'error',signal:AbortSignal.timeout(8000),
      headers:{Accept:'application/json'},
      body:new URLSearchParams({
        client_id:clientId,client_secret:clientSecret,code,code_verifier:verifier,
        redirect_uri:'http://127.0.0.1:'+port+'/callback'
      })
    });
    if (!grant.ok) return;
    const token=await grant.json();
    // A reused OAuth app can inherit scopes authorized in older grants.
    if (!token.access_token || token.scope!=='' || token.token_type!=='bearer') return;
    const response=await upstream('https://api.github.com/user',{
      redirect:'error',signal:AbortSignal.timeout(8000),
      headers:{Accept:'application/vnd.github+json','User-Agent':'PlayDock-Identity',
        Authorization:'Bearer '+token.access_token}
    });
    if (!response.ok) return;
    const user=await response.json();
    if (!Number.isSafeInteger(user.id) || user.id<=0 || !/^[a-zA-Z0-9-]{1,39}$/.test(user.login || '')) return;
    return {id:user.id,login:user.login,avatarUrl:user.avatar_url};
  }

  return createServer({requestTimeout:10000,headersTimeout:8000},async (req,res)=>{
    function send(status,data={}) {
      res.writeHead(status,{'Content-Type':'application/json','Cache-Control':'no-store','X-Content-Type-Options':'nosniff'});
      res.end(JSON.stringify(data));
    }
    if (req.method!=='POST' || !['/start','/complete'].includes(req.url)) return send(404);
    if (req.headers.origin || !/^application\/json(?:;|$)/i.test(req.headers['content-type'] || '')) return send(415);

    let body;
    try {
      const chunks=[];
      let size=0;
      for await (const bytes of req) {
        size+=bytes.length;
        if (size>4096) return send(413);
        chunks.push(bytes);
      }
      body=JSON.parse(Buffer.concat(chunks).toString('utf8'));
      if (!body || typeof body!=='object') return send(400);
    } catch { return send(400); }

    if (req.url==='/start') {
      const {port,challenge}=body;
      if (body.clientId!==clientId || !Number.isInteger(port) || port<1024 || port>65535 || !proof(challenge)) return send(400);
      const now=Date.now();
      for (const [key,value] of pending) if (value.expires<=now) pending.delete(key);
      if (pending.size>=1024) return send(429);
      const state=randomBytes(32).toString('base64url');
      pending.set(state,{port,challenge,expires:now+timeout});
      return send(200,{state});
    }

    const {state,verifier,code}=body;
    if (!proof(state) || !proof(verifier) || typeof code!=='string' || !/^[a-zA-Z0-9_-]{1,512}$/.test(code)) return send(400);
    const attempt=pending.get(state);
    if (!attempt || attempt.expires<=Date.now() ||
      createHash('sha256').update(verifier).digest('base64url')!==attempt.challenge) return send(403);
    pending.delete(state); // consume before the first await to prevent concurrent redemption
    try {
      const user=await profile(code,verifier,attempt.port);
      if (!user) return send(403);
      return send(200,{state,...user});
    } catch { return send(502); }
  });
}

if (process.argv[1] && import.meta.url===pathToFileURL(process.argv[1]).href) {
  const server=createIdentityServer({
    clientId:process.env.PLAYDOCK_GITHUB_CLIENT_ID,
    clientSecret:process.env.PLAYDOCK_GITHUB_CLIENT_SECRET
  });
  server.listen(Number(process.env.PORT || 8787),'127.0.0.1');
}
