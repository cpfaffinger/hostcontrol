// Run: node tests/js/logview.test.cjs  (real lines from the hosts; classifier in src/HostControl.Hub/wwwroot/js/logview.js)
const L = require(require('path').join(__dirname, '../../src/HostControl.Hub/wwwroot/js/logview.js'));
const cases = [
 ['2026-12-04T20:17:44.291249912Z 8.217.145.188 - - [04/Dec/2026:21:17:44 +0100] "GET / HTTP/1.1" 200 2073 "-" "Mozilla"', 'access', 200],
 ['2026-12-04T20:23:38.748Z 138.246.253.45 - - [04/Dec/2026:21:23:38 +0100] "GET /robots.txt HTTP/1.1" 404 431 "-" "M"', 'access', 404],
 ['2026-12-04T20:23:38.748Z 1.2.3.4 - - [04/Dec/2026:21:23:38 +0100] "POST /api HTTP/1.1" 502 431 "-" "M"', 'error', 502],
 ['2026-12-04T12:48:58.574440406Z [Fri Dec 04 13:48:58.574369 2026] [authz_core:error] [pid 19489:tid 19489] [client 35.225.108.166:0] AH01630: client denied', 'error'],
 ['2026-12-04T12:48:58.574440406Z [Fri Dec 04 13:48:58.574369 2026] [mpm_prefork:notice] [pid 1] AH00163: Apache configured', 'info'],
 ['2026-12-04T12:48:58.574440406Z [Fri Dec 04 13:48:58 2026] [php:warn] [pid 1] PHP Warning:  Undefined variable', 'warn'],
 ['lsg-api  | 2026-12-04T03:15:50.320216259Z (node:1) [FSTDEP023] FastifyDeprecation: disableRequestLogging option is deprecated.', 'warn'],
 ['lsg-api  | 2026-12-04T03:15:50.365079052Z {"level":30,"time":1796354150363,"pid":1,"msg":"Server listening at http://127.0.0.1:3000"}', 'info'],
 ['lsg-web  | 2026-12-04T03:15:49.760555592Z 2026/12/04 03:15:49 [notice] 1#1: start worker process 29', 'info'],
 ['lsg-web  | 2026-12-04T03:15:49.760555592Z 2026/12/04 03:15:49 [error] 1#1: *5 connect() failed (111)', 'error'],
 ['app-1  | 2026-12-04T20:34:48.090177437Z {"level":30,"time":1,"reqId":"req-1qo","res":{"statusCode":200},"responseTime":12.0,"msg":"request completed"}', 'access', 200],
 ['app-1  | 2026-12-04T20:34:48.090177437Z {"level":50,"time":1,"msg":"db down","err":{"message":"x"}}', 'error'],
 ['db-1   | 2026-12-04T08:41:10.560499243Z 2026-12-04 09:41:10.560 CET [26] LOG:  checkpoint complete: wrote 21 buffers', 'info'],
 ['db-1   | 2026-12-04T08:41:10.560499243Z 2026-12-04 09:41:10.560 CET [26] ERROR:  relation "x" does not exist', 'error'],
 ['db-1   | 2026-12-04T08:41:10.560499243Z 2026-12-04 09:41:10.560 CET [26] FATAL:  password authentication failed', 'error'],
 ['2026-12-04T08:41:10.560499243Z PHP Fatal error:  Uncaught TypeError: x', 'error'],
 ['2026-12-04T08:41:10.560499243Z #0 /var/www/html/index.php(12): foo()', 'error'],
 ['2026-12-04T08:41:10.560499243Z level=warn msg="slow query"', 'warn'],
 ['2026-12-04T08:41:10.560499243Z Starting server on port 80', 'plain'],
 ['2026-12-04T08:41:10.560499243Z Tests: 0 errors', 'plain'],
 ['web-1  | 2026-12-04T08:41:10Z [2026-12-04 08:41:10] production.ERROR: SQLSTATE[HY000]', 'error'],
 ['lsg-web  | 2026-12-04T03:15:49.1Z 10-listen-on-ipv6-by-default.sh: info: Getting the checksum of /etc/nginx/conf.d/default.conf', 'info'],
 ['lsg-web  | 2026-12-04T03:15:49.1Z /docker-entrypoint.sh: Launching /docker-entrypoint.d/30-tune-worker-processes.sh', 'info'],
 ['lsg-web  | 2026-12-04T03:15:49.1Z /docker-entrypoint.sh: Configuration complete; ready for start up', 'info'],
 ['2026-12-04T08:41:10.5Z warning: unable to resolve host foo', 'warn'],
 ['2026-12-04T08:41:10.5Z app: error: connection refused', 'error'],
 ['2026-12-04T08:41:10.5Z GET /information.html done', 'plain'],
 ['2026-12-04T12:48:58.6Z [Fri Dec 04 13:48:58.673474 2026] [authz_core:error] [pid 19722:tid 19722] [client 35.225.108.166:0] AH01630: client denied by server configuration: /var/www/html/.env', 'access', 403],
 ['2026-12-04T12:48:58.6Z [Fri Dec 04 13:48:58.673474 2026] [php:error] [pid 1] [client 1.2.3.4:0] script \'/var/www/html/wp-login.php\' not found or unable to stat', 'access', 404],
 ['2026-12-04T12:48:58.6Z [Fri Dec 04 13:48:58.673474 2026] [php:error] [pid 1] [client 1.2.3.4:0] PHP Fatal error:  Uncaught Error: Call to undefined function foo()', 'error'],
 // Wiki.js colours its level with ANSI codes
 ['2026-12-05T11:45:13.382Z 2026-12-05T11:45:13.382Z [MASTER] \u001b[32minfo\u001b[39m: Pulled latest locale updates for German', 'info'],
 ['2026-12-05T11:45:13.382Z 2026-12-05T11:45:13.382Z [JOB] \u001b[31merror\u001b[39m: Database connection failed', 'error'],
];
let bad = 0;
const lines = L.parse(cases.map(c => c[0]).join('\n'));
cases.forEach((c, i) => { const l = lines[i]; const ok = l.level === c[1] && (c[2] === undefined || l.status === c[2]);
  if (!ok) { bad++; console.log('FAIL', c[1], '->', l.level, l.status, '|', l.msg.slice(0, 80)); } });
// Display: tag per line and the request/status parts of an access line.
const expect = (what, got, want) => { if (JSON.stringify(got) !== JSON.stringify(want)) { bad++; console.log('FAIL', what, JSON.stringify(got)); } };
expect('label access', L.label(lines[0]), '200');
expect('label error', L.label(lines[9]), 'FEHLER');
expect('label 5xx', L.label(lines[2]), '502');
expect('label plain', L.label(lines[18]), '–');
expect('segments access', L.segments(lines[0].msg, 200).map(p => p[0]), [null, 'req', null, 'st2', null]);
expect('segments req', L.segments(lines[0].msg, 200)[1][1], 'GET /');
expect('segments joined', L.segments(lines[1].msg, 404).map(p => p[1]).join(''), lines[1].msg);
expect('segments plain', L.segments('hello', null), [[null, 'hello']]);
// Long lines (a payload in one line) must not freeze the page: each of these took seconds with a quadratic pattern.
expect('level in a long line', L.classify('Warning: ' + 'x'.repeat(100000)).level, 'warn');
expect('deprecation inside a word', L.classify('(node:1) FastifyDeprecationWarning x').level, 'warn');
expect('level of a long access line', L.classify(`1.2.3.4 - - [04/Dec/2026:21:17:44 +0100] "GET /?${'x'.repeat(50000)} HTTP/1.1" 502 1 "-" "M"`), { level: 'error', status: 502 });
expect('level of a long JSON line', L.classify(`{"level":50,"msg":"${'x'.repeat(50000)}"}`).level, 'error');
const long = { word: 'a'.repeat(64000), words: 'abc '.repeat(16000), quotes: '"A '.repeat(20000), request: '"GET ' + 'a '.repeat(30000), path: '"GET /' + 'a-'.repeat(32000), slashes: '/a'.repeat(32000), brackets: 'a a a ['.repeat(9000), spaces: ' '.repeat(64000) + 'a' };
for (const [name, msg] of Object.entries(long)) {
  const start = process.hrtime.bigint();
  L.parse(msg); L.segments(msg, 200);
  const ms = Number(process.hrtime.bigint() - start) / 1e6;
  if (ms > 200) { bad++; console.log('FAIL', `long line of ${name}: ${ms.toFixed(0)} ms`); }
}
console.log(`${cases.length - bad}/${cases.length} ok; container of #7: ${lines[6].container}; time: ${L.formatTime(lines[0].time)}`);
process.exit(bad ? 1 : 0);
