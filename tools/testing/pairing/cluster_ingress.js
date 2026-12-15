// Loopback only. Fault selection is private to the owner of this disposable fixture.
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const https = require('node:https');
const fixture = path.join(process.env.NETRATEL_PAIRING_RUNTIME_ROOT, 'actual-pair');
const { products } = JSON.parse(fs.readFileSync(path.join(fixture, 'private-state.json')));
const nr = products.netratel;
const tls = {
  key: fs.readFileSync(path.join(fixture, 'netratel/keys/gateway-key.pem')),
  cert: fs.readFileSync(path.join(fixture, 'netratel/keys/gateway.pem')),
};
const mode = path.join(fixture, 'route.json');
const journal = path.join(fixture, 'ingress.jsonl');
function forward(product) {
  return (req, res) => {
    if (req.url === '/__fixture/health') return res.end('ok');
    const { replica, fault, target } = fs.existsSync(mode) ? JSON.parse(fs.readFileSync(mode)) : {};
    const port = product === 'netratel' ? (replica === 2 ? nr.secondApiPort : nr.internalApiPort) : products.rateldesk.apiPort;
    const affected = target === product;
    const discovery = req.url === '/api/pairing/v1/metadata';
    const exchange = req.url === '/api/pairing/v1/exchange';
    const deletion = req.method === 'DELETE' && req.url.startsWith('/api/pairing/v1/');
    const report = event => fs.appendFileSync(journal, JSON.stringify({
      product, replica: product === 'netratel' ? replica || 1 : 1, event,
      reference: /^[0-9a-f]{32}$/.test(req.headers['x-correlation-id']) ? req.headers['x-correlation-id'] : null
    }) + '\n', { mode: 0o600 });
    if (affected && discovery && req.socket.encrypted && fault === 'reverse-deadline') {
      // Complete DNS and trusted TLS, then withhold the advertised API's headers until
      // the real reverse-discovery budget expires. Bound the fault if a client regresses.
      report('reverse-headers-withheld');
      const limit = setTimeout(() => res.destroy(), 26000);
      res.on('close', () => clearTimeout(limit));
      return;
    }
    if (affected && ((discovery && fault === 'discovery' && replica === 1) || (deletion && fault === 'offline'))) {
      report(discovery ? 'discovery-blocked' : 'delete-blocked');
      res.writeHead(503).end();
      return;
    }
    const upstream = http.request({ host: '127.0.0.1', port, method: req.method, path: req.url, headers: req.headers }, response => {
      if (exchange && response.statusCode === 200 && affected && fault === 'lost-response') {
        // The application has committed its receipt. Discard all bytes, then break the downstream socket.
        response.on('end', () => { report('committed-response-dropped'); res.destroy(); });
        response.resume();
        return;
      }
      if (exchange && response.statusCode === 200) report('exchange-returned');
      if (deletion && response.statusCode === 204) report('delete-confirmed');
      res.writeHead(response.statusCode, response.headers);
      response.pipe(res);
    });
    upstream.on('error', () => { if (!res.headersSent) res.writeHead(502); res.end(); });
    req.pipe(upstream);
  };
}
http.createServer(forward('netratel')).listen(nr.apiPort, '127.0.0.1');
for (const [name, entry] of Object.entries(products))
  https.createServer(tls, forward(name)).listen(Number(new URL(entry.publicApiOrigin).port), '127.0.0.1');
