/* Winhance-FS documentation: small progressive enhancements. Every page works without this file. */
(function () {
  'use strict';
  var root = document.documentElement;
  root.classList.add('js');

  // Reveal sections, drive bars and charts as they scroll into view (CSS only animates when motion is allowed).
  var targets = document.querySelectorAll('.reveal, .atlas, .chart');
  if ('IntersectionObserver' in window) {
    var io = new IntersectionObserver(function (entries) {
      entries.forEach(function (e) {
        if (e.isIntersecting) { e.target.classList.add('in'); io.unobserve(e.target); }
      });
    }, { rootMargin: '0px 0px -8% 0px', threshold: 0.08 });
    targets.forEach(function (t) { io.observe(t); });
  } else {
    targets.forEach(function (t) { t.classList.add('in'); });
  }

  // Screenshots open in a lightbox; without JavaScript the link opens the full picture.
  var box = null;
  function openBox(href, alt, caption) {
    if (!box) {
      box = document.createElement('dialog');
      box.className = 'lightbox';
      box.setAttribute('aria-label', 'Screenshot');
      box.innerHTML = '<button type="button" aria-label="Close">×</button><img alt=""><p></p>';
      document.body.appendChild(box);
      box.querySelector('button').addEventListener('click', function () { box.close(); });
      box.addEventListener('click', function (ev) { if (ev.target === box) box.close(); });
    }
    var img = box.querySelector('img');
    img.src = href; img.alt = alt || '';
    box.querySelector('p').textContent = caption || '';
    if (typeof box.showModal === 'function') { box.showModal(); } else { window.location.href = href; }
  }
  document.addEventListener('click', function (ev) {
    var a = ev.target.closest ? ev.target.closest('a.zoom') : null;
    if (!a || ev.ctrlKey || ev.metaKey || ev.shiftKey) return;
    var img = a.querySelector('img');
    // Use the picture that is on screen (light or dark version).
    var href = img && img.currentSrc ? img.currentSrc : a.getAttribute('href');
    var fig = a.closest('figure');
    var cap = fig && fig.querySelector('figcaption') ? fig.querySelector('figcaption').textContent : '';
    ev.preventDefault();
    openBox(href, img ? img.alt : '', cap.trim());
  });

  // Copy buttons on code blocks.
  if (navigator.clipboard) {
    document.querySelectorAll('pre').forEach(function (pre) {
      var b = document.createElement('button');
      b.type = 'button'; b.className = 'copy'; b.textContent = 'Copy';
      b.addEventListener('click', function () {
        var code = pre.querySelector('code') || pre;
        navigator.clipboard.writeText(code.innerText.replace(/\n$/, '')).then(function () {
          b.textContent = 'Copied'; setTimeout(function () { b.textContent = 'Copy'; }, 1500);
        });
      });
      pre.appendChild(b);
    });
  }
})();
