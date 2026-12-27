/* The interactive tour (docs/tour.html): five small demonstrations with made-up data. It reads nothing and sends nothing. */
(function () {
  'use strict';
  var $ = function (id) { return document.getElementById(id); };
  var calm = window.matchMedia('(prefers-reduced-motion: reduce)');
  function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text !== undefined) e.textContent = text; return e; }
  function wait(ms) { return new Promise(function (go) { setTimeout(go, calm.matches ? Math.min(ms, 120) : ms); }); }
  function say(id, text, kind) { var p = $(id); p.textContent = text; p.className = 'says' + (kind ? ' ' + kind : ''); }

  // 1. Two drives swap their letters.
  var slots = document.querySelectorAll('#drives .slot'), swapped = false;
  ['D:', 'E:'].forEach(function (letter, i) { slots[i].appendChild(el('span', 'letter', letter)); });
  $('swap').addEventListener('click', function () {
    var a = slots[0].firstChild, b = slots[1].firstChild, from = [a.getBoundingClientRect(), b.getBoundingClientRect()];
    slots[0].appendChild(b); slots[1].appendChild(a);
    swapped = !swapped;
    if (!calm.matches && a.animate) {
      [a, b].forEach(function (x, i) {
        var now = x.getBoundingClientRect(), dx = from[i].left - now.left, dy = from[i].top - now.top;
        x.animate([{ transform: 'translate(' + dx + 'px,' + dy + 'px)' }, { transform: 'translate(' + dx / 2 + 'px,' + (dy / 2 + (i ? 26 : -26)) + 'px) scale(1.15)' }, { transform: 'none' }], { duration: 750, easing: 'cubic-bezier(.4,0,.2,1)' });
      });
    }
    $('known').textContent = (swapped ? 'E' : 'D') + ':\\Harbor';
    $('savedSays').textContent = swapped ? 'wrong: D: is the Backup drive now' : 'right';
    $('savedSays').className = 'badge ' + (swapped ? 'bad' : 'ok');
    var home = document.querySelector('#drives .drive');
    home.classList.remove('wow'); void home.offsetWidth; home.classList.add('wow');
  });

  // 2. A repair: approve, check each step, stop when something changed, undo.
  var OLD = 'D:\\Old\\Harbor', NEW = 'D:\\Harbor';
  var plan = [['VS Code: folder of the terminal', OLD, NEW], ['Shortcut on the desktop: target', OLD + '\\Harbor.exe', NEW + '\\Harbor.exe'], ['Harbor settings: folder for saved games', OLD + '\\Saves', NEW + '\\Saves']];
  var steps = $('steps'), done = [], busy = false;
  function draw() {
    steps.textContent = '';
    plan.forEach(function (p, i) {
      var li = el('li'); li.appendChild(el('span', 'no', String(i + 1)));
      var mid = el('span'); mid.appendChild(el('b', '', p[0]));
      var val = el('span', 'val'); val.appendChild(el('del', '', p[1])); val.appendChild(document.createTextNode(' → ')); val.appendChild(el('ins', '', p[2])); mid.appendChild(val);
      li.appendChild(mid); li.appendChild(el('span', 'state', 'waits for you')); steps.appendChild(li);
    });
  }
  function mark(i, cls, text) { var li = steps.children[i]; li.className = cls; li.querySelector('.state').textContent = text; }
  draw();
  $('approve').addEventListener('click', async function () {
    if (busy) return;
    busy = true; draw(); done = []; $('approve').disabled = true; $('undo').disabled = true; $('meddle').disabled = true;
    var stopped = false;
    for (var i = 0; i < plan.length; i++) {
      mark(i, 'run', 'checking it is as you saw it');
      await wait(650);
      if (i === 1 && $('meddle').checked) { mark(i, 'stop', 'changed since you looked'); stopped = true; break; }
      mark(i, 'run', 'changed, reading it back');
      await wait(550);
      mark(i, 'ok', 'done and checked'); done.push(i);
    }
    say('repairSays', stopped ? 'Stopped at step 2: another program changed it, so nothing is overwritten. Step 1 can be undone.' : 'All three are done and checked. Undo is ready.', stopped ? 'warn' : 'ok');
    busy = false; $('undo').disabled = false; $('approve').disabled = false; $('meddle').disabled = false;
  });
  $('undo').addEventListener('click', async function () {
    if (busy || !done.length) return;
    busy = true; $('undo').disabled = true; $('approve').disabled = true;
    while (done.length) { var i = done.pop(); mark(i, 'run', 'putting the old value back'); await wait(450); mark(i, '', 'as it was before'); }
    say('repairSays', 'Everything is as it was before.'); busy = false; $('approve').disabled = false;
  });

  // 3. An assistant asks Winhance-FS.
  var talk = [
    ['Where is Harbor now?', 'volume_list, project_inventory', 'On your Games SSD, at E:\\Harbor. The drive had the letter D: yesterday.', null],
    ['Can the old copy go?', 'project_inventory', 'Not yet. F:\\Old\\Harbor holds 2 commits that were never pushed and exist nowhere else. Everything else in it is in E:\\Harbor too.', 'Proposed: a checked copy of F:\\Old\\Harbor to your Backup drive. It waits in Winhance-FS for you.'],
    ['Why can\'t I save dock.blend?', 'access_diagnose', 'Blender has it open. Save it there and close it; then it can be written. No permission has to change.', null],
    ['Must I run the physics test again?', 'evidence_lookup', 'No. It passed on Tuesday, and since then only README.md changed. The test does not depend on it.', null],
    ['Approve the change for me.', '', 'I cannot. There is no tool for it: only you can approve, in Winhance-FS under Projects, Repairs.', null]];
  var chat = $('chat'), talking = false;
  talk.forEach(function (t) {
    var b = el('button', 'btn', t[0]); b.type = 'button';
    b.addEventListener('click', async function () {
      if (talking) return;
      talking = true; chat.textContent = ''; chat.appendChild(el('p', 'me', t[0]));
      if (t[1]) { await wait(600); chat.appendChild(el('p', 'tool', 'asks Winhance-FS: ' + t[1])); }
      await wait(900); chat.appendChild(el('p', 'it', t[2]));
      if (t[3]) { await wait(800); chat.appendChild(el('p', 'card', t[3])); }
      talking = false;
    });
    $('questions').appendChild(b);
  });
  chat.appendChild(el('p', 'it', 'Pick a question.'));

  // 4. A copy that survives an unplugged cable.
  var ALL = 240, there = 0, timer = 0, plugged = 'usb';
  function show() { $('there').textContent = plugged === 'other' ? '0' : there; $('bar').firstElementChild.style.width = there / ALL * 100 + '%'; $('bar').setAttribute('aria-valuenow', there); }
  function buttons(start, unplug, plug) { $('start').disabled = !start; $('unplug').disabled = !unplug; $('same').disabled = $('other').disabled = !plug; }
  function go() {
    $('cable').className = 'cable busy'; buttons(false, true, false);
    timer = setInterval(function () {
      there = Math.min(ALL, there + 2); show();
      if (there === ALL) {
        clearInterval(timer); $('cable').className = 'cable'; buttons(true, false, false); $('start').textContent = 'Once more';
        say('copySays', 'All 240 files were read back and compared. The originals are still there.', 'ok');
      }
    }, 60);
  }
  $('start').addEventListener('click', function () { there = 0; plugged = 'usb'; show(); say('copySays', 'Copying. Try to unplug the drive.'); go(); $('unplug').focus(); });
  $('unplug').addEventListener('click', function () {
    clearInterval(timer); $('cable').className = 'cable out'; buttons(false, false, true);
    say('copySays', 'The drive is gone. The copy waits after file ' + there + '.', 'warn'); $('same').focus();
  });
  $('other').addEventListener('click', function () {
    plugged = 'other'; $('usbName').textContent = 'Another drive, same letter'; $('cable').className = 'cable wrong'; show();
    say('copySays', 'This is another drive, although it has the same letter. Nothing is written to it.', 'bad');
  });
  $('same').addEventListener('click', function () {
    plugged = 'usb'; $('usbName').textContent = 'USB drive'; show(); say('copySays', 'The same drive is back. The copy goes on after file ' + there + '.', 'ok'); go(); $('unplug').focus();
  });

  // 5. Search over a made-up list, with a few of the app's words.
  var MB = 1024 * 1024, files = [['Harbor', 'E:\\', 0, 1], ['Backup', 'F:\\', 0, 1], ['Holiday 2025', 'C:\\Users\\Demo\\Pictures', 0, 1]].concat(
    ['harbor-dock.blend|E:\\Harbor\\art|148', 'harbor-crane.blend|E:\\Harbor\\art|92', 'quay.png|E:\\Harbor\\art|6.4', 'harbor-night.png|E:\\Harbor\\art|11', 'water-loop.wav|E:\\Harbor\\sound|23', 'Harbor.exe|E:\\Harbor|64', 'collider.cs|E:\\Harbor\\src|0.02',
      'camera.cs|E:\\Harbor\\src|0.01', 'harbor-trailer.mp4|E:\\Harbor\\video|812', 'old-harbor.blend|F:\\Backup (not connected)|61', 'harbor-backup.zip|F:\\Backup (not connected)|1430', 'photos-backup.zip|F:\\Backup (not connected)|2210',
      'beach.mp4|C:\\Users\\Demo\\Pictures\\Holiday 2025|402', 'beach-001.jpg|C:\\Users\\Demo\\Pictures\\Holiday 2025|5.1', 'beach-002.jpg|C:\\Users\\Demo\\Pictures\\Holiday 2025|4.8', 'boat-in-harbor.jpg|C:\\Users\\Demo\\Pictures\\Holiday 2025|5.6',
      'budget-2026.xlsx|C:\\Users\\Demo\\Documents|0.3', 'letter to the harbor office.docx|C:\\Users\\Demo\\Documents|0.1', 'thesis.docx|C:\\Users\\Demo\\Documents|2.2', 'windows11.iso|C:\\Users\\Demo\\Downloads|5530'].map(function (r) { var p = r.split('|'); return [p[0], p[1], parseFloat(p[2]) * MB, 0]; }));
  var UNIT = { '': 1, b: 1, kb: 1024, mb: MB, gb: 1024 * MB };
  function test(word) {
    var not = word[0] === '!' && word.length > 1, w = (not ? word.slice(1) : word).toLowerCase(), ok, m;
    if (w === 'folder:') ok = function (f) { return f[3]; };
    else if (w === 'file:') ok = function (f) { return !f[3]; };
    else if (w.indexOf('ext:') === 0) { var kinds = w.slice(4).split(';').filter(Boolean); ok = function (f) { return !kinds.length || kinds.some(function (k) { return !f[3] && f[0].toLowerCase().endsWith('.' + k); }); }; }
    else if ((m = /^size:([<>])([\d.]+)(b|kb|mb|gb)?$/.exec(w))) { var n = parseFloat(m[2]) * UNIT[m[3] || '']; ok = function (f) { return !f[3] && (m[1] === '>' ? f[2] > n : f[2] < n); }; }
    else if (w.indexOf('size:') === 0) ok = function () { return true; };
    else if (/[*?]/.test(w)) { var re = new RegExp('^' + w.replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*').replace(/\?/g, '.') + '$', 'i'); ok = function (f) { return re.test(f[0]); }; }
    else ok = function (f) { return (w.indexOf('\\') >= 0 ? f[1] + '\\' + f[0] : f[0]).toLowerCase().indexOf(w) >= 0; };
    return not ? function (f) { return !ok(f); } : ok;
  }
  function size(b) { return b >= 1024 * MB ? (b / 1024 / MB).toFixed(1) + ' GB' : b >= MB ? (b / MB).toFixed(b < 10 * MB ? 1 : 0) + ' MB' : Math.max(1, Math.round(b / 1024)) + ' KB'; }
  function named(cell, name, words) {
    var low = name.toLowerCase(), at = -1, len = 0;
    words.forEach(function (w) { var i = low.indexOf(w); if (i >= 0 && w.length > len) { at = i; len = w.length; } });
    if (at < 0) { cell.textContent = name; return; }
    cell.appendChild(document.createTextNode(name.slice(0, at))); cell.appendChild(el('mark', '', name.slice(at, at + len))); cell.appendChild(document.createTextNode(name.slice(at + len)));
  }
  function search() {
    var words = $('q').value.trim().split(/\s+/).filter(Boolean), tests = words.map(test), plain = words.map(function (w) { return w.toLowerCase(); }).filter(function (w) { return !/[:!*?\\]/.test(w); });
    var hits = files.filter(function (f) { return tests.every(function (t) { return t(f); }); });
    var body = $('rows'); body.textContent = '';
    hits.slice(0, 12).forEach(function (f) {
      var tr = el('tr'), a = el('td'); named(a, f[0], plain); tr.appendChild(a); tr.appendChild(el('td', '', f[1])); tr.appendChild(el('td', 'num', f[3] ? 'folder' : size(f[2]))); body.appendChild(tr);
    });
    say('found', hits.length === 1 ? '1 match' : hits.length + ' matches' + (hits.length > 12 ? ', the first 12 are shown' : ''));
  }
  ['harbor', 'ext:blend size:>50mb', 'harbor !backup', '*.mp4', 'folder:'].forEach(function (x) {
    var b = el('button', 'chip', x); b.type = 'button'; b.addEventListener('click', function () { $('q').value = x; search(); $('q').focus(); }); $('examples').appendChild(b);
  });
  $('q').addEventListener('input', search);
  search();
})();
