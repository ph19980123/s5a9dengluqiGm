/* S5A9 GM 登录页脚本（同源、无外链、无内联 eval）。
 *
 * 为什么不用 WebCrypto：GM 网页跑在 HTTP 上，浏览器只在安全上下文（https / localhost）
 * 才提供 window.crypto.subtle，公网 http 下拿不到。这里用纯 JS 实现 SHA-256 / HMAC / PBKDF2，
 * 口令明文始终留在本页内存里，只把 HMAC(派生密钥, 一次性 nonce) 的 proof 发出去。
 * nonce 一次性、60 秒过期，抓包也无法重放。
 */
(function () {
  'use strict';

  var K = new Uint32Array([
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2
  ]);

  function rotr(value, bits) { return (value >>> bits) | (value << (32 - bits)); }

  function sha256(bytes) {
    var length = bytes.length;
    var total = (((length + 9 + 63) >> 6) << 6);
    var buffer = new Uint8Array(total);
    buffer.set(bytes);
    buffer[length] = 0x80;
    var view = new DataView(buffer.buffer);
    view.setUint32(total - 8, Math.floor(length / 0x20000000));
    view.setUint32(total - 4, (length << 3) >>> 0);

    var H = new Uint32Array([0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
      0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19]);
    var W = new Uint32Array(64);
    for (var offset = 0; offset < total; offset += 64) {
      for (var i = 0; i < 16; i++) W[i] = view.getUint32(offset + i * 4);
      for (i = 16; i < 64; i++) {
        var s0 = rotr(W[i - 15], 7) ^ rotr(W[i - 15], 18) ^ (W[i - 15] >>> 3);
        var s1 = rotr(W[i - 2], 17) ^ rotr(W[i - 2], 19) ^ (W[i - 2] >>> 10);
        W[i] = (W[i - 16] + s0 + W[i - 7] + s1) >>> 0;
      }
      var a = H[0], b = H[1], c = H[2], d = H[3], e = H[4], f = H[5], g = H[6], h = H[7];
      for (i = 0; i < 64; i++) {
        var S1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
        var ch = (e & f) ^ (~e & g);
        var t1 = (h + S1 + ch + K[i] + W[i]) >>> 0;
        var S0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
        var maj = (a & b) ^ (a & c) ^ (b & c);
        var t2 = (S0 + maj) >>> 0;
        h = g; g = f; f = e; e = (d + t1) >>> 0;
        d = c; c = b; b = a; a = (t1 + t2) >>> 0;
      }
      H[0] = (H[0] + a) >>> 0; H[1] = (H[1] + b) >>> 0; H[2] = (H[2] + c) >>> 0; H[3] = (H[3] + d) >>> 0;
      H[4] = (H[4] + e) >>> 0; H[5] = (H[5] + f) >>> 0; H[6] = (H[6] + g) >>> 0; H[7] = (H[7] + h) >>> 0;
    }
    var out = new Uint8Array(32);
    var outView = new DataView(out.buffer);
    for (i = 0; i < 8; i++) outView.setUint32(i * 4, H[i]);
    return out;
  }

  function hmacSha256(key, message) {
    var block = new Uint8Array(64);
    if (key.length > 64) key = sha256(key);
    block.set(key);
    var inner = new Uint8Array(64 + message.length);
    var outer = new Uint8Array(96);
    for (var i = 0; i < 64; i++) {
      inner[i] = block[i] ^ 0x36;
      outer[i] = block[i] ^ 0x5c;
    }
    inner.set(message, 64);
    outer.set(sha256(inner), 64);
    return sha256(outer);
  }

  // PBKDF2-HMAC-SHA256，dkLen = 32（正好一个块），与服务端 Rfc2898DeriveBytes.Pbkdf2 对齐。
  function pbkdf2(passwordBytes, saltBytes, iterations) {
    var block = new Uint8Array(saltBytes.length + 4);
    block.set(saltBytes);
    block[saltBytes.length + 3] = 0x01;
    var u = hmacSha256(passwordBytes, block);
    var t = new Uint8Array(u);
    for (var round = 1; round < iterations; round++) {
      u = hmacSha256(passwordBytes, u);
      for (var i = 0; i < 32; i++) t[i] ^= u[i];
    }
    return t;
  }

  function base64(bytes) {
    var text = '';
    for (var i = 0; i < bytes.length; i++) text += String.fromCharCode(bytes[i]);
    return btoa(text);
  }

  function fromBase64(text) {
    var raw = atob(text.replace(/\s+/g, ''));
    var bytes = new Uint8Array(raw.length);
    for (var i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
    return bytes;
  }

  var form = document.getElementById('login-form');
  var notice = document.getElementById('notice');
  var button = document.getElementById('submit');
  var userInput = document.getElementById('user');
  var passwordInput = document.getElementById('password');
  var rememberInput = document.getElementById('remember');

  function show(text, ok) {
    notice.textContent = text;
    notice.className = ok ? 'notice ok' : 'notice';
    notice.hidden = false;
  }

  function busy(on, text) {
    button.disabled = on;
    button.textContent = on ? (text || '登录中…') : '登录';
  }

  async function submit(event) {
    event.preventDefault();
    var user = (userInput.value || '').trim();
    var password = passwordInput.value || '';
    if (!user || !password) { show('请输入账号与口令。'); return; }
    busy(true, '获取挑战…');
    var challenge;
    try {
      var response = await fetch('/gm/login', {
        method: 'GET', credentials: 'same-origin', cache: 'no-store',
        headers: { 'Accept': 'application/json', 'X-GM-Request': '1' }
      });
      if (response.status === 503) { show('服务端未配置管理员口令，请联系运维。'); busy(false); return; }
      if (!response.ok) { show('无法获取登录挑战（HTTP ' + response.status + '）。'); busy(false); return; }
      challenge = await response.json();
    } catch (error) {
      show('网络错误：' + (error && error.message ? error.message : error));
      busy(false);
      return;
    }
    busy(true, '派生密钥…');
    await new Promise(function (resolve) { setTimeout(resolve, 30); });
    var started = Date.now();
    var key = pbkdf2(new TextEncoder().encode(password), fromBase64(challenge.salt), challenge.iterations | 0);
    var proof = base64(hmacSha256(key, new TextEncoder().encode(challenge.nonce)));
    passwordInput.value = '';
    busy(true, '校验中…（' + ((Date.now() - started) / 1000).toFixed(1) + 's）');
    try {
      var verify = await fetch('/gm/login', {
        method: 'POST', credentials: 'same-origin', cache: 'no-store',
        headers: { 'Content-Type': 'application/json', 'X-GM-Request': '1', 'Accept': 'application/json' },
        body: JSON.stringify({ user: user, nonce: challenge.nonce, proof: proof, remember: rememberInput ? !!rememberInput.checked : true })
      });
      if (verify.status === 200) {
        show('登录成功，正在进入工作台…', true);
        window.location.replace(returnTarget());
        return;
      }
      var detail = '';
      try { var payload = await verify.json(); detail = payload && payload.error ? payload.error : ''; } catch (ignored) { }
      show(detail || ('登录失败（HTTP ' + verify.status + '）'));
    } catch (error) {
      show('网络错误：' + (error && error.message ? error.message : error));
    }
    busy(false);
    passwordInput.focus();
  }

  // 回到用户原本想去的页面：优先 ?next=（同源 GM 路径），其次是前端在 401 时存下的 hash。
  function returnTarget() {
    try {
      var next = new URLSearchParams(window.location.search).get('next');
      if (next && next.indexOf('/gm') === 0 && next.indexOf('//') !== 0) return next;
      var saved = window.sessionStorage.getItem('gm.returnTo');
      if (saved) { window.sessionStorage.removeItem('gm.returnTo'); if (saved.indexOf('/gm') === 0) return saved; }
    } catch (ignored) { }
    return '/gm/';
  }

  form.addEventListener('submit', submit);
  // 供自检脚本在 Node 里对照 RFC 向量验证实现（浏览器端不暴露口令相关状态）。
  window.S5A9Login = { sha256: sha256, hmacSha256: hmacSha256, pbkdf2: pbkdf2, base64: base64 };
})();
