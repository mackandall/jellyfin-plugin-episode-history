/*
 * Episode History — "Find missing episodes…" in jellyfin-web's "..." menu of a show or a season
 * (its details page, or its card). Opens a dialog of the episodes that have aired but were never
 * recorded or watched here (GET /EpisodeHistory/Missing, by TVmaze's episode list), in three
 * tabs: Airing soon (with Record), Not in the guide, and By season; "Record the ones that fit"
 * (POST /EpisodeHistory/Missing/Record) and the Keep watching switch (POST/DELETE
 * /EpisodeHistory/Missing/Watch), which records the rest when they turn up in the guide.
 * Loaded by guidemenu.js. VERSION-SENSITIVE as the other menu scripts: the menu is
 * `.actionSheet.opened .actionSheetScroller`, opened from a card's [data-action="menu"], a
 * right-click, or the details page's `.btnMoreCommands` (jellyfin-web 12.x).
 */
(function () {
  'use strict';

  var MENU_ID = 'episodehistory-findmissing';
  var DIALOG_ID = 'ehMissingDialog';
  var menuItemId = null;
  var menuClickedAt = 0;
  var types = {};

  function api(method, path, query) {
    var apiClient = window.ApiClient;
    return apiClient.ajax({ type: method, url: apiClient.getUrl(path, query || {}), dataType: 'json' });
  }

  function send(method, path, query, body) {
    var apiClient = window.ApiClient;
    return apiClient.ajax({
      type: method,
      url: apiClient.getUrl(path, query || {}),
      data: body ? JSON.stringify(body) : undefined,
      contentType: body ? 'application/json' : undefined
    });
  }

  function failure(err, fallback) {
    if (err && err.status === 403) {
      return Promise.resolve('Only users allowed to manage recordings can do that.');
    }
    if (!err || typeof err.json !== 'function') {
      return Promise.resolve(fallback);
    }
    return err.json().then(function (b) { return (b && b.Message) || fallback; }).catch(function () { return fallback; });
  }

  function rememberMenuTarget(e, isContextMenu) {
    var target = e.target;
    if (!target || !target.closest) {
      return;
    }
    var holder = target.closest('.card[data-id], .listItem[data-id]');
    if (holder && holder.classList.contains('actionSheetMenuItem')) {
      return;
    }
    if (holder && (isContextMenu || target.closest('[data-action="menu"]'))) {
      menuItemId = holder.getAttribute('data-id');
      menuClickedAt = Date.now();
    } else if (target.closest('.btnMoreCommands')) {
      menuItemId = null;
      menuClickedAt = Date.now();
    }
  }

  document.addEventListener('click', function (e) { rememberMenuTarget(e, false); }, true);
  document.addEventListener('contextmenu', function (e) { rememberMenuTarget(e, true); }, true);

  function menuTarget() {
    if (Date.now() - menuClickedAt > 5000) {
      return null;
    }
    if (menuItemId) {
      return menuItemId;
    }
    var hash = window.location.hash || '';
    var q = hash.indexOf('?');
    return hash.indexOf('#/details') === 0 && q !== -1 ? new URLSearchParams(hash.slice(q + 1)).get('id') : null;
  }

  // A show or a season (and its number), asked once per item.
  function typeOf(id) {
    if (!types[id]) {
      var apiClient = window.ApiClient;
      types[id] = apiClient.getItem(apiClient.getCurrentUserId(), id)
        .then(function (item) { return item && (item.Type === 'Series' || item.Type === 'Season') ? item : null; })
        .catch(function () { return null; });
    }
    return types[id];
  }

  function checkMenu() {
    var scroller = document.querySelector('.actionSheet.opened .actionSheetScroller');
    var id = menuTarget();
    if (!scroller || !id || scroller.querySelector('[data-id="' + MENU_ID + '"]') || scroller.getAttribute('data-eh-missing') === id) {
      return;
    }
    scroller.setAttribute('data-eh-missing', id);
    typeOf(id).then(function (item) {
      if (!item || !scroller.isConnected || scroller.querySelector('[data-id="' + MENU_ID + '"]')) {
        return;
      }
      var b = document.createElement('button');
      b.setAttribute('is', 'emby-button');
      b.type = 'button';
      b.className = 'listItem listItem-button actionSheetMenuItem emby-button';
      b.setAttribute('data-id', MENU_ID);
      b.innerHTML = '<span class="actionsheetMenuItemIcon listItemIcon listItemIcon-transparent material-icons manage_search" aria-hidden="true"></span>'
        + '<div class="listItemBody actionsheetListItemBody"><div class="listItemBodyText actionSheetItemText">Find missing episodes…</div></div>';
      b.addEventListener('click', function () {
        openDialog(item.Type === 'Season' ? (item.SeriesId || item.Id) : item.Id, item.Type === 'Season' ? item.IndexNumber : null, item.Type === 'Season' ? item.SeriesName : item.Name);
      });
      scroller.appendChild(b);
    });
  }

  // ---- the dialog ----------------------------------------------------------------------------

  function el(tag, style, text) {
    var e = document.createElement(tag);
    if (style) {
      e.setAttribute('style', style);
    }
    if (text !== undefined && text !== null) {
      e.textContent = text;
    }
    return e;
  }

  function button(text, primary, onClick) {
    var b = el('button', 'border:0;border-radius:4px;padding:.5em 1em;font:inherit;font-weight:600;cursor:pointer;white-space:nowrap;'
      + (primary ? 'background:#00a4dc;color:#fff;' : 'background:#3a3a3a;color:#eee;'), text);
    b.type = 'button';
    b.addEventListener('click', onClick);
    return b;
  }

  function when(iso) {
    var d = new Date(iso);
    return d.toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric' }) + ', '
      + d.toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });
  }

  function airingText(a) {
    return when(a.Start) + ' · ' + [a.ChannelName, a.ChannelNumber].filter(Boolean).join(' ');
  }

  function plural(n, what) {
    return n + ' ' + what + (n === 1 ? '' : 's');
  }

  function recordProgram(programId) {
    return api('GET', 'LiveTv/Timers/Defaults', { programId: programId }).then(function (d) {
      return send('POST', 'LiveTv/Timers', null, d);
    });
  }

  function openDialog(seriesId, season, show) {
    var old = document.getElementById(DIALOG_ID);
    if (old) {
      old.remove();
    }
    var tab = 'soon';
    var shade = el('div', 'position:fixed;inset:0;z-index:99999;background:rgba(0,0,0,.6);display:flex;align-items:flex-start;justify-content:center;padding-top:6vh;');
    shade.id = DIALOG_ID;
    var box = el('div', 'width:min(760px,94vw);max-height:84vh;overflow:auto;background:#202020;color:#eee;border-radius:8px;box-shadow:0 20px 50px rgba(0,0,0,.6);padding:22px 26px;display:flex;flex-direction:column;gap:12px;');
    shade.appendChild(box);
    shade.addEventListener('click', function (e) { if (e.target === shade) { shade.remove(); } });
    document.addEventListener('keydown', function esc(e) {
      if (e.key === 'Escape') {
        shade.remove();
        document.removeEventListener('keydown', esc);
      }
    });
    document.body.appendChild(shade);

    var message = '';
    function load() {
      box.innerHTML = '';
      var head = el('div', 'display:flex;justify-content:space-between;align-items:center;gap:12px;');
      head.appendChild(el('div', 'font-size:1.3em;font-weight:700;', 'Missing episodes · ' + show + (season != null ? ' · Season ' + season : '')));
      head.appendChild(button('Close', false, function () { shade.remove(); }));
      box.appendChild(head);
      box.appendChild(el('div', 'color:#bbb;', 'Looking up the episode list and the guide…'));
      api('GET', 'EpisodeHistory/Missing', { seriesId: seriesId, season: season == null ? undefined : season })
        .then(draw)
        .catch(function () {
          box.lastChild.textContent = 'Couldn\'t look them up (Episode History needs updating?).';
        });
    }

    function draw(r) {
      box.removeChild(box.lastChild);
      if (r.Problem) {
        box.appendChild(el('div', 'color:#e6b86a;', r.Problem));
        return;
      }
      var notIn = r.Missing - r.AirSoon;
      box.appendChild(el('div', 'color:#bbb;', r.Missing === 0
        ? 'Nothing missing: all ' + r.Aired + ' aired episodes are here.'
        : r.Missing + ' of ' + r.Aired + ' missing · ' + r.AirSoon + ' in the guide' + (r.Scheduled ? ' (' + r.Scheduled + ' already set)' : '')
          + ' · ' + notIn + ' not in the guide' + (r.EmptySeasons.length ? ' · seasons you have none of left out: ' + r.EmptySeasons.join(', ') : '')));
      if (message) {
        box.appendChild(el('div', 'color:#00a4dc;', message));
      }
      if (r.Missing === 0) {
        return;
      }

      var tabs = el('div', 'display:flex;gap:8px;flex-wrap:wrap;');
      [['soon', 'Airing soon (' + r.AirSoon + ')'], ['notin', 'Not in the guide (' + notIn + ')'], ['seasons', 'By season']].forEach(function (t) {
        if (t[0] === 'seasons' && season != null) {
          return;
        }
        var b = el('button', 'border:0;border-radius:14px;padding:5px 12px;font:inherit;cursor:pointer;' + (tab === t[0] ? 'background:#00a4dc;color:#fff;' : 'background:#333;color:#eee;'), t[1]);
        b.type = 'button';
        b.addEventListener('click', function () { tab = t[0]; redraw(); });
        tabs.appendChild(b);
      });
      box.appendChild(tabs);
      var list = el('div', '');
      box.appendChild(list);

      function row(cols) {
        var d = el('div', 'display:grid;grid-template-columns:70px minmax(0,1fr) auto;gap:14px;align-items:center;padding:9px 0;border-top:1px solid #333;');
        cols.forEach(function (c) { d.appendChild(c); });
        return d;
      }

      function redraw() {
        [].slice.call(tabs.children).forEach(function (b, i) {
          var key = ['soon', 'notin', 'seasons'][i];
          b.style.background = tab === key ? '#00a4dc' : '#333';
          b.style.color = tab === key ? '#fff' : '#eee';
        });
        list.innerHTML = '';
        if (tab === 'seasons') {
          r.Seasons.forEach(function (s) {
            list.appendChild(row([
              el('b', '', 'Season ' + s.Season),
              el('span', '', s.Missing === 0 ? 'Complete (' + s.Aired + ')' : s.Missing + ' of ' + s.Aired + ' missing' + (s.AirSoon ? ' · ' + s.AirSoon + ' in the guide' : '')),
              s.Missing === 0 ? el('span', 'color:#7fc8a9;', '✓') : button('Show', false, function () { openDialog(seriesId, s.Season, show); })
            ]));
          });
          return;
        }
        var eps = r.Episodes.filter(function (m) { return tab === 'soon' ? m.Airings.length > 0 : m.Airings.length === 0; });
        if (!eps.length) {
          list.appendChild(el('div', 'color:#999;padding:8px 0;', tab === 'soon' ? 'None of them is in the guide.' : 'All of them are in the guide.'));
        }
        eps.forEach(function (m) {
          var label = 'S' + m.Season + 'E' + m.Episode;
          var info = el('div', 'min-width:0;');
          info.appendChild(el('div', 'font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;', m.Title || ('Episode ' + m.Episode)));
          var action;
          if (m.Airings.length) {
            var set = m.Airings.filter(function (a) { return a.Recording; })[0];
            var free = m.Airings.filter(function (a) { return !a.OnNow && !a.Recording && !a.Clash; })[0];
            var next = m.Airings.filter(function (a) { return !a.OnNow; })[0] || m.Airings[0];
            var shown = set || free || next;
            info.appendChild(el('div', 'color:' + (!set && !free ? '#e6b86a' : '#bbb') + ';font-size:.9em;',
              airingText(shown) + (!set && !free && next.Clash ? ' · no free tuner' : '') + (m.Airings.length > 1 ? ' · ' + (m.Airings.length - 1) + ' more' : '')));
            if (set) {
              action = el('span', 'color:#ff8a8a;font-weight:600;white-space:nowrap;', '● Scheduled');
            } else if (!next.OnNow || free) {
              action = button(free ? 'Record' : 'Record anyway', !!free, function () {
                action.disabled = true;
                recordProgram((free || next).ProgramId)
                  .then(function () { message = 'Recording ' + label + ' ' + airingText(free || next) + '.'; load(); })
                  .catch(function (e) { failure(e, 'It couldn\'t be scheduled.').then(function (t) { message = t; load(); }); });
              });
            } else {
              action = el('span', 'color:#999;', 'On now');
            }
          } else {
            info.appendChild(el('div', 'color:#999;font-size:.9em;', m.Waiting ? 'Waiting for it to turn up in the guide' : 'Not in the guide' + (r.GuideUntil ? ' (it runs to ' + new Date(r.GuideUntil).toLocaleDateString(undefined, { month: 'short', day: 'numeric' }) + ')' : '')));
            action = el('span', 'color:' + (m.Waiting ? '#7fc8a9' : '#999') + ';white-space:nowrap;', m.Waiting ? 'Waiting' : '');
          }
          list.appendChild(row([el('b', '', label), info, action]));
        });
      }
      redraw();

      var watchRow = el('label', 'display:flex;gap:10px;align-items:flex-start;border-top:1px solid #333;padding-top:12px;cursor:pointer;');
      var box2 = el('input', 'margin-top:3px;');
      box2.type = 'checkbox';
      box2.checked = !!r.Watching;
      var words = el('span', '');
      words.appendChild(el('span', '', 'Keep watching the guide and record missing episodes when they turn up'));
      words.appendChild(el('br'));
      words.appendChild(el('span', 'color:#999;font-size:.9em;', 'Checked every half hour; each is recorded at an airing with a free tuner, and JellyDVR Schedule\'s alerts say when one is found.'));
      watchRow.appendChild(box2);
      watchRow.appendChild(words);
      box2.addEventListener('change', function () {
        var q = { seriesId: seriesId, season: season == null ? undefined : season };
        (box2.checked ? send('POST', 'EpisodeHistory/Missing/Watch', q) : send('DELETE', 'EpisodeHistory/Missing/Watch', q))
          .then(function () { message = box2.checked ? 'Watching the guide for them.' : 'Stopped watching the guide for them.'; load(); })
          .catch(function (e) { failure(e, 'That didn\'t work.').then(function (t) { message = t; load(); }); });
      });
      box.appendChild(watchRow);

      var buttons = el('div', 'display:flex;justify-content:flex-end;gap:10px;');
      buttons.appendChild(button('Close', false, function () { shade.remove(); }));
      if (r.Fit > 0) {
        buttons.appendChild(button('Record the ' + plural(r.Fit, 'episode') + ' that fit', true, function () {
          send('POST', 'EpisodeHistory/Missing/Record', { seriesId: seriesId, season: season == null ? undefined : season })
            .then(function (res) {
              return res && typeof res.json === 'function' ? res.json() : res;
            })
            .then(function (res) { message = (res && res.Message) || 'Recording them.'; load(); })
            .catch(function (e) { failure(e, 'They couldn\'t be scheduled.').then(function (t) { message = t; load(); }); });
        }));
      }
      box.appendChild(buttons);
    }

    load();
  }

  var scheduled = false;
  new MutationObserver(function () {
    if (!scheduled) {
      scheduled = true;
      window.requestAnimationFrame(function () {
        scheduled = false;
        checkMenu();
      });
    }
  }).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
})();
