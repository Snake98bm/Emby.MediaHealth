define(['loading'], function (loading) {
    'use strict';

    var pluginId = '27febe6d-0e83-4dcd-a564-2cecaf4780c2';
    var bools = ['CheckMovies', 'CheckEpisodes', 'CheckNewFiles', 'RunSideBySide', 'PauseWhilePlaying', 'DecodeTests', 'AutoFixPixelShape', 'KeepChecksums', 'AutoTrimSilentTail', 'LimitFixSpeed', 'NotifyOnFindings', 'ShowInSidebar', 'AutoUpdate', 'RestartForUpdate', 'UpdateToBeta'];
    var ints = ['HeavyJobsAtOnce', 'MaxMinutesPerRun', 'MaxReadMBps', 'ZeroSampleStepMiB', 'RecheckDays', 'DeepCheckMaxMinutes', 'KeepBackupDays', 'KeepLogDays', 'KeepFreeGb', 'SilentBelowDb'];
    var texts = ['OnlyPathContains', 'SkipExtensions', 'BackupMode', 'BackupFolder', 'DeepCheck', 'TmdbApiKey'];

    function api() { return globalThis.ApiClient || window.ApiClient; }
    function getJson(path, query) { return api().getJSON(api().getUrl(path, query)); }
    function post(path, body) {
        return api().ajax({ type: 'POST', url: api().getUrl(path), data: JSON.stringify(body || {}), contentType: 'application/json', dataType: 'json' });
    }

    // navigator.clipboard only exists on https or localhost; Emby is often plain http on the LAN.
    function copyText(text) {
        if (navigator.clipboard && window.isSecureContext) return navigator.clipboard.writeText(text);
        return new Promise(function (ok, fail) {
            var t = document.createElement('textarea');
            t.value = text;
            t.style.position = 'fixed';
            t.style.opacity = '0';
            document.body.appendChild(t);
            t.select();
            var done = false;
            try { done = document.execCommand('copy'); } catch (e) { }
            document.body.removeChild(t);
            if (done) ok(); else fail();
        });
    }

    function h(tag, attrs, children) {
        var e = document.createElement(tag);
        Object.keys(attrs || {}).forEach(function (k) {
            var v = attrs[k];
            if (v == null || v === false) return;
            if (k === 'text') e.textContent = v;
            else if (k === 'class') e.className = v;
            else if (k.slice(0, 2) === 'on') e.addEventListener(k.slice(2), v);
            else e.setAttribute(k, v === true ? '' : v);
        });
        (children || []).forEach(function (c) { if (c != null) e.appendChild(typeof c === 'string' ? document.createTextNode(c) : c); });
        return e;
    }

    return function (view) {
        var timer = null;
        var updateTimer = null;
        var openState = {};
        var ticks = {};
        var scrolls = {};
        function el(id) { return view.querySelector('#' + id); }

        // The box that scrolls the page: Emby's own scroller when it has one, else the window.
        function scroller() {
            for (var e = view; e && e !== document.body; e = e.parentElement) {
                var o = window.getComputedStyle(e).overflowY;
                if ((o === 'auto' || o === 'scroll') && e.scrollHeight > e.clientHeight + 1) return e;
            }
            return null;
        }
        function scrollBy(d) { var s = scroller(); if (s) s.scrollTop += d; else window.scrollBy(0, d); }
        var lastGroups = null, lastBackups = null;

        function draw(r) {
            // Where the list sits on screen now: after drawing it is put back there, so a line that appears above it
            // (what is being fixed, the queue) doesn't push what you are reading down the page.
            var listTop = el('mhGroups').getBoundingClientRect().top;
            // One thing per line: what you just asked for, the check, the counts, the last fixes.
            var lines = [];
            if (r.Message) lines.push(r.Message);
            if (r.Status) lines.push('Check: ' + r.Status);
            lines.push(r.Checked + ' files checked so far, ' + r.WithProblems + ' with problems.');
            if (r.FixStatus) lines.push('Last fixes: ' + r.FixStatus);
            el('mhStatus').textContent = lines.join('\n');
            // One line per queue that is working or has something waiting, each with its own "Next" list.
            var queues = r.Queues || null, qbox = el('mhQueues');
            if (queues && qbox.getAttribute('data-shown') !== JSON.stringify(queues)) {
                qbox.setAttribute('data-shown', JSON.stringify(queues));
                var tops = {};
                Array.prototype.forEach.call(qbox.querySelectorAll('.mh-qnext'), function (x) { tops[x.getAttribute('data-q')] = x.scrollTop; });
                qbox.textContent = '';
                queues.forEach(function (q) {
                    var parts = [h('div', {}, [h('b', { text: q.Name + ': ' }), q.Now || (q.Name === 'Delete' ? 'waiting for another job to let go of the file' : 'waiting for a free slot')])];
                    if (q.NextCount) {
                        var lines = (q.Next || []).map(function (w, i) { return h('div', { text: (i + 1) + '. ' + w }); });
                        if (q.NextCount > lines.length) lines.push(h('div', { text: lines.length ? '… and ' + (q.NextCount - lines.length) + ' more' : q.NextCount + ' files waiting' }));
                        if ((q.Next || []).length) lines.unshift(h('div', { style: 'font-weight:600', text: 'Next (' + q.NextCount + ' waiting):' }));
                        parts.push(h('div', { class: 'mh-qnext', 'data-q': q.Name }, lines));
                    }
                    qbox.appendChild(h('div', { class: 'mh-queue' }, parts));
                });
                Array.prototype.forEach.call(qbox.querySelectorAll('.mh-qnext'), function (x) { if (tops[x.getAttribute('data-q')]) x.scrollTop = tops[x.getAttribute('data-q')]; });
            }
            var now = el('mhFixNow');
            now.style.display = r.FixNow && !queues ? '' : 'none';
            now.textContent = r.FixNow ? 'Now: ' + r.FixNow : '';
            var next = el('mhFixNext'), waiting = queues ? [] : (r.FixNext || []);
            next.style.display = waiting.length ? '' : 'none';
            if (next.getAttribute('data-shown') !== JSON.stringify(waiting)) {
                next.setAttribute('data-shown', JSON.stringify(waiting));
                var top = next.scrollTop;
                next.textContent = '';
                if (waiting.length) {
                    next.appendChild(h('div', { style: 'font-weight:600', text: 'Next (' + (r.FixNextCount || waiting.length) + ' waiting):' }));
                    waiting.forEach(function (w, i) { next.appendChild(h('div', { text: (i + 1) + '. ' + w })); });
                    if (r.FixNextCount > waiting.length) next.appendChild(h('div', { text: '… and ' + (r.FixNextCount - waiting.length) + ' more' }));
                }
                next.scrollTop = top;
            }
            el('mhRun').disabled = r.Running;
            // Shown only while a check or a fix is running.
            el('mhStop').style.display = r.Running ? '' : 'none';
            el('mhStop').disabled = false;
            // Drawn again only when something in it changed: a refresh with the same list leaves the page alone.
            var groups = JSON.stringify(r.Groups || []), backups = JSON.stringify(r.Backups || []);
            if (groups !== lastGroups) { lastGroups = groups; drawGroups(r.Groups || []); }
            if (backups !== lastBackups) { lastBackups = backups; drawBackups(r.Backups || []); }
            var problem = el('mhBackupProblem');
            problem.textContent = r.BackupProblem ? 'Nothing is fixed or deleted right now: ' + r.BackupProblem + '.' : '';
            problem.style.display = r.BackupProblem ? '' : 'none';
            var moved = el('mhGroups').getBoundingClientRect().top - listTop;
            if (moved && view.querySelector('[data-panel=problems]') && el('mhGroups').offsetParent) scrollBy(moved);
            clearTimeout(timer);
            if (r.Running) timer = setTimeout(refresh, 10000);
        }

        // Starts the item in this browser at a given second. Emby's own player does the playing; when it can't be
        // reached from a plugin page, the item's page is opened and the time is said instead.
        function playFrom(f, say) {
            var options = { ids: [f.ItemId], startPositionTicks: Math.round(f.PlayAt * 10000000), serverId: api().serverId() };
            function fallback() {
                say('Could not start it from here. The item is open now: play it' + (f.PlayAt > 0 ? ' and jump to ' + f.PlayAtText : '') + '.');
                window.location.hash = '#!/item?id=' + f.ItemId + '&serverId=' + api().serverId();
            }
            function start(m) {
                var manager = m && (m.default || m.playbackManager || m);
                if (!manager || typeof manager.play !== 'function') return fallback();
                try { Promise.resolve(manager.play(options)).catch(fallback); } catch (e) { fallback(); }
            }
            try {
                if (window.Emby && typeof window.Emby.importModule === 'function')
                    window.Emby.importModule('./modules/common/playback/playbackmanager.js').then(start, fallback);
                else if (typeof require === 'function') require(['playbackManager'], start, fallback);
                else fallback();
            } catch (e) { fallback(); }
        }

        // The side-by-side pictures stay open through the page's own refreshes: kept by path.
        var shapePreviews = {};
        // The pictures themselves, kept apart from which comparison is open: they are fetched ahead for every file
        // listed with an unusual picture shape, so a comparison opens with its pictures ready.
        // { path: { got: { spot: promise }, done: { spot: true } } }
        var shapeGot = {};
        var shapeWaiting = [], shapeBusy = 0;
        function shapePics(path) { return shapeGot[path] || (shapeGot[path] = { got: {}, done: {} }); }
        function shapeFetch(path, spot) {
            var pics = shapePics(path);
            if (!pics.got[spot]) {
                pics.got[spot] = getJson('MediaHealth/ShapePreview', { Path: path, Spot: spot });
                pics.got[spot].then(function (p) { if (p && p.Jpeg) pics.done[spot] = true; else delete pics.got[spot]; }, function () { delete pics.got[spot]; });
            }
            return pics.got[spot];
        }
        // Two requests at a time for the whole page; the file whose comparison is open goes first.
        function shapePump() {
            while (shapeBusy < 2 && shapeWaiting.length) {
                var job = shapeWaiting.shift();
                if (shapePics(job.path).got[job.spot]) continue;
                shapeBusy++;
                var next = function () { shapeBusy--; shapePump(); };
                shapeFetch(job.path, job.spot).then(next, next);
            }
        }
        function shapePreload(path, spots, first) {
            var pics = shapePics(path);
            if (pics.asked && !first) return;
            pics.asked = true;
            var jobs = [];
            for (var i = 1; i <= (spots || 10); i++) jobs.push({ path: path, spot: i });
            if (first) shapeWaiting = jobs.concat(shapeWaiting.filter(function (j) { return j.path !== path; }));
            else shapeWaiting = shapeWaiting.concat(jobs);
            shapePump();
        }

        function shapeBox(f, g, draw) {
            var box = h('div', { class: 'mh-shapes' });
            // Which moment is shown, and the pictures already fetched: { spot: 1, got: { 1: promise } }.
            function state() { return shapePreviews[f.Path]; }
            // The large view: one dark layer over the whole window, shared by all rows; Esc, the X or a click beside
            // the pictures closes it.
            function layer(make) {
                var l = document.getElementById('mhShapeLayer');
                if (!l && make) {
                    l = h('div', { id: 'mhShapeLayer', class: 'mh-shapelayer' });
                    document.body.appendChild(l);
                }
                return l;
            }
            function small() {
                var st = state();
                if (st) st.big = false;
                var l = layer(false);
                if (l) l.parentNode.removeChild(l);
                document.removeEventListener('keydown', onKey);
                if (st) load();
            }
            function onKey(e) { if (e.key === 'Escape') small(); }
            function show(p) {
                var big = !!(state() && state().big);
                var into = box;
                box.innerHTML = '';
                if (big) {
                    var l = layer(true);
                    l.innerHTML = '';
                    l.onclick = function (e) { if (e.target === l) small(); };
                    document.removeEventListener('keydown', onKey);
                    document.addEventListener('keydown', onKey);
                    into = h('div', { class: 'mh-shapebig' });
                    into.appendChild(h('button', { type: 'button', class: 'mh-btn mh-small mh-shapeclose', text: '✕ Close', onclick: small }));
                    into.appendChild(h('div', { style: 'font-weight:600;word-break:break-all', text: String(f.Path || '').split(/[\\/]/).pop() }));
                    l.appendChild(into);
                    box.appendChild(h('div', { class: 'mh-help', text: 'Shown large.' }));
                }
                var spots = p.Spots || 1, spot = p.Spot || 1;
                function step(by) { state().spot = (state().spot - 1 + by + spots) % spots + 1; load(); }
                var nav = h('div', { class: 'mh-shapenav' }, [
                    h('button', { type: 'button', class: 'mh-btn mh-small', text: '◀', title: 'The moment before', onclick: function () { step(-1); } }),
                    h('span', { text: 'Picture ' + spot + ' of ' + spots + (p.At ? ' (at ' + p.At + ')' : '') }),
                    h('button', { type: 'button', class: 'mh-btn mh-small', text: '▶', title: 'The next moment', onclick: function () { step(1); } })
                ]);
                if (!p.Jpeg) { if (p.Spots) into.appendChild(nav); into.appendChild(h('div', { class: 'mh-help', text: p.Note || 'No picture could be read.' })); return; }
                var src = 'data:image/jpeg;base64,' + p.Jpeg;
                // Small: 150 high. Large: as high as fits with every shape side by side in one row.
                var high = 150;
                var wide = p.Now + (p.Options || []).reduce(function (sum, o) { return sum + o.Shape; }, 0);
                var gaps = 16 * (p.Options || []).length + 80;
                // Small: all shapes in one row where the column is wide enough for them at 100 high or more.
                var room = box.clientWidth || 0;
                if (!big && room > 0) high = Math.max(100, Math.min(150, Math.floor((room - 16 * (p.Options || []).length) / wide)));
                if (big) {
                    high = Math.max(150, Math.floor(Math.min(window.innerHeight - 260, (window.innerWidth - gaps) / wide)));
                }
                else nav.appendChild(h('button', { type: 'button', class: 'mh-btn mh-small', text: 'Make big', title: 'Shows the pictures as large as the window allows', onclick: function () { state().big = true; load(); } }));
                var name = String(f.Path || '').split(/[\\/]/).pop();
                function figure(label, shape, action) {
                    var parts = [
                        h('img', { src: src, alt: label, title: big ? '' : 'Click to make it big', style: 'display:block;height:' + high + 'px;width:' + Math.round(high * shape) + 'px' + (big ? '' : ';cursor:zoom-in'), onclick: big ? null : function () { state().big = true; load(); } }),
                        h('div', { class: 'mh-help', text: label })
                    ];
                    if (action) parts.push(h('button', { type: 'button', class: 'mh-btn mh-small', text: (action.ToMkv ? 'Make MKV at ' : 'Set to ') + action.Label, title: action.ToMkv ? 'Copies the AVI into an MKV shown at this shape (no re-encode), checks it, and keeps the AVI as a backup' : 'Writes a copy shown at this shape (no re-encode), checks it, and keeps the original as a backup', onclick: function () {
                        if (!window.confirm(action.ToMkv
                            ? 'Copy this AVI into an MKV shown at ' + action.Label + '?\n' + name + '\nNothing is re-encoded. The AVI is kept as a backup, and Restore puts it back.'
                            : 'Set the picture shape of this file to ' + action.Label + '?\n' + name + '\nThe video is copied, not re-encoded, and the original is kept as a backup.')) return;
                        post('MediaHealth/Fix', { Paths: f.Path, Kind: g.Kind, Action: action.Action }).then(draw);
                    } }));
                    return h('div', { class: 'mh-shape' }, parts);
                }
                var row = [figure('As it plays now (' + p.Width + '×' + p.Height + ', ' + p.Now.toFixed(2) + ':1)', p.Now, null)];
                (p.Options || []).forEach(function (o) { row.push(figure('At ' + o.Label + ' (' + o.Shape.toFixed(2) + ':1)', o.Shape, o.Action ? o : null)); });
                into.appendChild(nav);
                into.appendChild(h('div', { class: 'mh-shaperow' + (big ? ' mh-shaperow-big' : '') }, row));
                into.appendChild(h('div', { class: 'mh-help', text: 'Pick the one where faces and round things look right. The arrows show other moments of the film.' + (p.Note ? ' ' + p.Note : '') }));
            }
            function fetchSpot(st, spot) { return shapeFetch(f.Path, spot); }
            function load() {
                var st = state(), spot = st.spot;
                if (!shapePics(f.Path).done[spot]) {
                    if (!box.firstChild) box.textContent = 'Reading a picture from the file…';
                    else { box.style.opacity = '.5'; var busy = layer(false); if (busy) busy.style.opacity = '.85'; }
                }
                fetchSpot(st, spot).then(function (p) {
                    box.style.opacity = '';
                    var busy = layer(false); if (busy) busy.style.opacity = '';
                    if (p && p.Jpeg && p.Spots > 1) shapePreload(f.Path, p.Spots, true);
                    if (state() === st && st.spot === spot) show(p);
                }, function () { box.style.opacity = ''; if (state() === st) box.textContent = 'Could not read it.'; });
            }
            var button = h('button', { type: 'button', class: 'mh-btn mh-small', text: 'Compare shapes side by side', onclick: function () {
                if (state()) { small(); delete shapePreviews[f.Path]; box.innerHTML = ''; return; }
                shapePreviews[f.Path] = { spot: 1 };
                load();
            } });
            if (state()) load();
            return h('div', { style: 'margin-top:.3em' }, [button, box]);
        }

        function itemLink(f) {
            if (!f.ItemId) return h('span', { text: f.Name || f.Path });
            return h('a', { href: '#!/item?id=' + f.ItemId + '&serverId=' + api().serverId(), class: 'button-link', text: f.Name || f.Path });
        }

        function drawGroups(groups) {
            var shapeAhead = 0;
            var box = el('mhGroups');
            // The page draws itself again every 10 seconds while a check runs: the groups that were opened or closed
            // by hand stay that way, and so do the ticked boxes.
            Array.prototype.forEach.call(box.querySelectorAll('details[data-kind]'), function (d) {
                openState[d.getAttribute('data-kind')] = d.open;
                var sc = d.querySelector('.mh-scroll');
                if (sc) scrolls[d.getAttribute('data-kind')] = sc.scrollTop;
                var ticked = ticks[d.getAttribute('data-kind')] = {};
                Array.prototype.forEach.call(d.querySelectorAll('input[data-path]:checked'), function (c) { ticked[c.getAttribute('data-path')] = true; });
            });
            var scroll = window.pageYOffset, own = scroller(), ownTop = own ? own.scrollTop : 0;
            // The box keeps its height while it is empty, so the page doesn't shrink and jump to its end.
            box.style.minHeight = box.offsetHeight + 'px';
            box.innerHTML = '';
            if (!groups.length) { box.appendChild(h('p', { text: 'No problems found.' })); return; }
            var category = null;
            groups.forEach(function (g) {
                // The groups come sorted by broad kind: a heading goes above the first group of each.
                if (g.CategoryTitle && g.Category !== category) {
                    category = g.Category;
                    var inIt = groups.filter(function (x) { return x.Category === category; });
                    var files = {};
                    inIt.forEach(function (x) { x.Items.forEach(function (f) { files[f.Path] = true; }); });
                    var count = Object.keys(files).length;
                    box.appendChild(h('h3', { class: 'mh-cat', text: g.CategoryTitle + ' (' + count + (count === 1 ? ' file)' : ' files)') }));
                }
                var ticked = ticks[g.Kind] || {};
                var fixable = g.Items.some(function (f) { return f.CanFix; });
                var rows = g.Items.map(function (f) {
                    // Every row can be ticked (for Mark ticked as fine); only the ones with data-fix go to a fix.
                    var tick = h('input', { type: 'checkbox', 'data-path': f.Path, 'data-fix': f.CanFix ? '1' : null });
                    if (ticked[f.Path]) tick.checked = true;
                    var ignore = h('button', { type: 'button', class: 'mh-btn mh-small', text: f.Ignored ? 'Put back' : 'Mark as fine', onclick: function () {
                        post('MediaHealth/Ignore', { Path: f.Path, Kind: g.Kind, Undo: f.Ignored, IncludeIgnored: el('mhShowIgnored').checked }).then(draw);
                    } });
                    // Under it, per row: read this one file again now, and (where the group's fix is a delete) delete it.
                    var rowButtons = [ignore];
                    if (!f.Ignored) {
                        // An automatic test, not a player: the row says so, and shows waiting, checking and the result.
                        var recheck = h('button', { type: 'button', class: 'mh-btn mh-small', text: f.Job ? 'Test queued' : 'Check if playable', title: 'An automatic test: the server reads this file again and tests whether it opens and its start and end play. Nothing opens or plays here; the result appears on this row.', onclick: function () {
                            recheck.disabled = true;
                            recheck.textContent = 'Test queued';
                            post('MediaHealth/Fix', { Paths: f.Path, Kind: g.Kind, Action: 'recheck' }).then(draw);
                        } });
                        if (f.Job) recheck.disabled = true;
                        rowButtons.push(recheck);
                        if (f.PlayAt !== null && f.PlayAt !== undefined && f.ItemId) {
                            var playSaid = h('div', { class: 'mh-help' });
                            rowButtons.push(h('button', { type: 'button', class: 'mh-btn mh-small', text: f.PlayAt > 0 ? 'Play from ' + f.PlayAtText : 'Play', title: f.PlayAt > 0 ? 'Plays it in this browser, starting 10 seconds before the spot, so you can see it for yourself' : 'Plays it in this browser from the start', onclick: function () {
                                playFrom(f, function (t) { playSaid.textContent = t; });
                            } }));
                            rowButtons.push(playSaid);
                        }
                        if (g.Confirm && f.CanFix) rowButtons.push(h('button', { type: 'button', class: 'mh-btn mh-small mh-danger', text: 'Delete file', onclick: function () {
                            var name = String(f.Path || '').split(/[\\/]/).pop();
                            if (!window.confirm('Delete this file?\n' + name + '\n\nA film\'s own folder goes with it (subtitles, .nfo, pictures) when no other video is in it.')) return;
                            post('MediaHealth/Fix', { Paths: f.Path, Kind: g.Kind, Action: '' }).then(draw);
                        } }));
                    }
                    var extra = [];
                    if (f.Job) extra.push(h('div', { class: 'mh-job', text: f.Job + '. The result will show here.' }));
                    if (f.ShapePreview && !f.Ignored) extra.push(shapeBox(f, g, draw));
                    if (f.ShapePreview && !f.Ignored && shapeAhead++ < 12) shapePreload(f.Path);
                    if (f.Suggest) {
                        extra.push(h('div', { class: 'mh-suggest' }, [
                            'Suggested match: ',
                            f.SuggestUrl ? h('a', { href: f.SuggestUrl, target: '_blank', rel: 'noopener noreferrer', class: 'button-link', text: f.Suggest }) : h('span', { text: f.Suggest })
                        ]));
                    }
                    if (g.Kind === 'nfo_broken' || g.Kind === 'nfo_empty' || g.Kind === 'show_nfo_broken') {
                        var shown = h('div', { style: 'display:none' });
                        if (f.NfoPath) extra.push(h('div', { class: 'mh-path', text: f.NfoPath }));
                        var fetched = null;
                        var nfo = function () { return fetched || (fetched = getJson('MediaHealth/Nfo', { Path: f.Path, Kind: g.Kind })); };
                        var said = h('span', { class: 'mh-help', style: 'margin-left:.6em' });
                        var say = function (t) { said.textContent = t; setTimeout(function () { if (said.textContent === t) said.textContent = ''; }, 5000); };
                        extra.push(h('div', { style: 'margin-top:.3em' }, [
                            h('button', { type: 'button', class: 'mh-btn mh-small', text: 'Show contents', onclick: function () {
                                if (shown.style.display === '') { shown.style.display = 'none'; return; }
                                shown.style.display = '';
                                shown.textContent = 'Reading…';
                                nfo().then(function (n) {
                                    shown.innerHTML = '';
                                    shown.appendChild(h('div', { class: 'mh-path', text: (n.Path ? n.Path + ' – ' : '') + (n.Note || '') }));
                                    if (n.Text) shown.appendChild(h('pre', { class: 'mh-nfo', text: n.Text }));
                                }, function () { fetched = null; shown.textContent = 'Could not read it.'; });
                            } }),
                            ' ',
                            // A browser won't open a link to a file on a share: the path is copied for Explorer's
                            // address bar instead, and the file itself can be saved from here.
                            h('button', { type: 'button', class: 'mh-btn mh-small', text: 'Copy path', onclick: function () {
                                nfo().then(function (n) {
                                    var path = n.Path || f.NfoPath;
                                    if (!path) { say(n.Note || 'The file is not there.'); return; }
                                    copyText(path).then(function () { say('Copied. Paste it into File Explorer\'s address bar.'); },
                                        function () { say('Could not copy: select the path above and copy it by hand.'); });
                                }, function () { fetched = null; say('Could not read it.'); });
                            } }),
                            ' ',
                            h('button', { type: 'button', class: 'mh-btn mh-small', text: 'Download file', onclick: function () {
                                nfo().then(function (n) {
                                    if (n.Base64 == null) { say(n.Note || 'It is too big to download from here.'); return; }
                                    var raw = atob(n.Base64), bytes = new Uint8Array(raw.length);
                                    for (var i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
                                    var url = URL.createObjectURL(new Blob([bytes], { type: 'application/octet-stream' }));
                                    var a = h('a', { href: url, download: n.Name || 'file.nfo' });
                                    document.body.appendChild(a);
                                    a.click();
                                    document.body.removeChild(a);
                                    setTimeout(function () { URL.revokeObjectURL(url); }, 10000);
                                    say(raw.length ? 'Saved to your Downloads folder.' : 'Saved to your Downloads folder (the file is empty: 0 bytes).');
                                }, function () { fetched = null; say('Could not read it.'); });
                            } }),
                            said
                        ]));
                        extra.push(shown);
                    }
                    // A file that is in other groups too is marked, with what else is listed for it.
                    var others = f.Others || [];
                    var multi = others.length ? h('div', { class: 'mh-multi', title: 'This file is listed in more than one group', text: (others.length + 1) + ' problems on this file. Also: ' + others.join('; ') }) : null;
                    return h('tr', { class: (f.Ignored ? 'mh-ignored' : '') + (multi ? ' mh-multirow' : '') }, [
                        h('td', {}, [tick]),
                        h('td', {}, [itemLink(f), h('div', { style: 'font-weight:600;word-break:break-all', text: String(f.Path || '').split(/[\\/]/).pop() }), h('div', { class: 'mh-path', text: f.Path + ' (' + f.SizeGiB + ' GiB)' }), multi]),
                        h('td', {}, [h('div', { text: f.Detail })].concat(extra)),
                        h('td', {}, [h('div', { class: 'mh-rowbtns' }, rowButtons)])
                    ]);
                });
                var table = h('table', {}, rows);
                function send(action) {
                    var paths = Array.prototype.map.call(table.querySelectorAll('input[data-fix]:checked'), function (c) { return c.getAttribute('data-path'); });
                    if (!paths.length) return;
                    if (g.Confirm && !action && !window.confirm(g.Confirm + ' (' + paths.length + ')')) return;
                    // One click, one send: the ticks come off and the buttons grey out at once, so a second click
                    // while the server is still answering can't send the same files again.
                    if (sending) return;
                    sending = true;
                    var button = action ? matchButton : fixButton, label = button.textContent;
                    Array.prototype.forEach.call(table.querySelectorAll('input[data-path]:checked'), function (c) { c.checked = false; });
                    enable();
                    button.textContent = 'Sent ' + paths.length + ' file' + (paths.length === 1 ? '' : 's') + '…';
                    function done() { sending = false; button.textContent = label; enable(); }
                    post('MediaHealth/Fix', { Paths: paths.join('\n'), Kind: g.Kind, Action: action }).then(function (r) {
                        done();
                        draw(r);
                    }, done);
                }
                var sending = false;
                var fixButton = h('button', { type: 'button', class: 'mh-btn mh-primary', text: g.FixLabel || 'Fix ticked files', onclick: function () { send(''); } });
                var matchButton = g.MatchNote ? h('button', { type: 'button', class: 'mh-btn mh-primary', text: 'Re-match ticked files to the suggested match', onclick: function () { send('match'); } })
                    : g.AltLabel ? h('button', { type: 'button', class: 'mh-btn mh-primary', text: g.AltLabel, onclick: function () { send(g.AltAction); } }) : null;
                // Nothing ticked, nothing to press.
                var fineButton = h('button', { type: 'button', class: 'mh-btn mh-small', text: 'Mark ticked as fine', onclick: function () {
                    var paths = Array.prototype.map.call(table.querySelectorAll('input[data-path]:checked'), function (c) { return c.getAttribute('data-path'); });
                    if (!paths.length) return;
                    post('MediaHealth/Ignore', { Paths: paths.join('\n'), Kind: g.Kind, IncludeIgnored: el('mhShowIgnored').checked }).then(function (r) {
                        Array.prototype.forEach.call(table.querySelectorAll('input[data-path]:checked'), function (c) { c.checked = false; });
                        draw(r);
                    });
                } });
                var againButton = h('button', { type: 'button', class: 'mh-btn mh-small', text: 'Check ticked again', title: 'Reads the ticked files again now, for example after you put a new copy in place', onclick: function () {
                    var paths = Array.prototype.map.call(table.querySelectorAll('input[data-path]:checked'), function (c) { return c.getAttribute('data-path'); });
                    if (!paths.length) return;
                    post('MediaHealth/Fix', { Paths: paths.join('\n'), Kind: g.Kind, Action: 'recheck' }).then(function (r) {
                        Array.prototype.forEach.call(table.querySelectorAll('input[data-path]:checked'), function (c) { c.checked = false; });
                        draw(r);
                    });
                } });
                var allTick = h('input', { type: 'checkbox', onchange: function () {
                    Array.prototype.forEach.call(table.querySelectorAll('input[data-path]'), function (c) { c.checked = allTick.checked; });
                    enable();
                } });
                function enable() {
                    var any = !!table.querySelector('input[data-fix]:checked');
                    fixButton.disabled = !any;
                    if (matchButton) matchButton.disabled = !any;
                    var all = table.querySelectorAll('input[data-path]').length, on = table.querySelectorAll('input[data-path]:checked').length;
                    fineButton.disabled = !on;
                    againButton.disabled = !on;
                    allTick.checked = on > 0 && on === all;
                }
                table.addEventListener('change', enable);
                enable();
                var buttons = fixable ? h('div', { style: 'padding:0 1em' }, [
                    matchButton ? h('div', { class: 'mh-buttons' }, [matchButton, h('span', { class: 'mh-help', text: g.MatchNote || g.AltNote })]) : null,
                    h('div', { class: 'mh-buttons' }, [fixButton, h('span', { class: 'mh-help', text: g.FixNote || '' })])
                ]) : null;
                var listBox = h('div', { class: 'mh-scroll' }, [table]);
                var open = openState.hasOwnProperty(g.Kind) ? openState[g.Kind] : groups.length <= 3;
                box.appendChild(h('details', { class: 'mh-group', 'data-kind': g.Kind, open: open }, [
                    h('summary', { text: g.Title + ' (' + g.Items.length + ')' }),
                    h('div', { class: 'mh-fix', text: 'Suggested fix: ' + g.Fix }),
                    buttons,
                    h('div', { class: 'mh-buttons', style: 'padding:0 1em' }, [h('label', { class: 'mh-check', style: 'margin:0' }, [allTick, ' Select all']), fineButton, againButton]),
                    listBox
                ]));
                // A long list scrolls in its own box, and stays where it was scrolled to when the page draws again.
                if (scrolls[g.Kind]) listBox.scrollTop = scrolls[g.Kind];
            });
            box.style.minHeight = '';
            if (own && own.scrollTop !== ownTop) own.scrollTop = ownTop;
            if (window.pageYOffset !== scroll) window.scrollTo(0, scroll);
        }

        function drawBackups(backups) {
            var box = el('mhBackups');
            var was = box.querySelector('.mh-scroll');
            var top = was ? was.scrollTop : 0;
            box.innerHTML = '';
            if (!backups.length) { box.appendChild(h('p', { text: 'No backups.' })); return; }
            var list = h('div', { class: 'mh-scroll' }, [h('table', {}, backups.map(function (b) {
                return h('tr', {}, [
                    h('td', { style: 'white-space:nowrap', text: b.Created }),
                    h('td', {}, [
                        h('div', { style: 'font-weight:600', text: String(b.OriginalPath || '').split(/[\\/]/).pop() }),
                        h('div', { text: b.Changes }),
                        h('div', { class: 'mh-path', text: b.OriginalPath }),
                        h('div', { class: 'mh-path', text: 'Backup: ' + b.BackupPath })
                    ]),
                    h('td', {}, [h('button', { type: 'button', class: 'mh-btn mh-small', text: 'Restore', onclick: function () {
                        post('MediaHealth/Restore', { Backups: b.BackupPath }).then(draw);
                    } })])
                ]);
            }))]);
            box.appendChild(list);
            list.scrollTop = top;
        }

        function refresh() {
            return getJson('MediaHealth/Results', { IncludeIgnored: el('mhShowIgnored').checked }).then(draw, function (e) {
                el('mhStatus').textContent = 'Could not load the results: ' + (e && e.status ? e.status : e);
            });
        }

        function drawUpdate(u) {
            el('mhVersion').textContent = u.Version ? 'v' + u.Version : '';
            var box = el('mhUpdate');
            box.textContent = u.Text || '';
            box.style.borderColor = u.Level === 'Failed' ? '#d05050' : u.Level === 'Warning' ? 'var(--mh-warn)' : '';
            el('mhUpdateCheck').disabled = u.Running;
            var install = el('mhUpdateInstall');
            install.style.display = u.Available && !u.Running ? '' : 'none';
            install.textContent = 'Install v' + (u.Available || '') + ' now';
            var notes = el('mhUpdateNotes');
            notes.style.display = u.ReleaseUrl ? '' : 'none';
            if (u.ReleaseUrl) notes.setAttribute('href', u.ReleaseUrl);
            clearTimeout(updateTimer);
            if (u.Running) updateTimer = setTimeout(loadUpdate, 4000);
        }

        var cleanTimer = null, cleanTicks = {};
        function cleanTicked() { return Array.prototype.map.call(view.querySelectorAll('#mhCleanList input:checked'), function (i) { return i.getAttribute('data-path'); }); }
        function drawClean(r) {
            el('mhCleanText').textContent = r.Text || '';
            el('mhCleanLook').disabled = !!r.Running;
            var box = el('mhCleanList');
            view.querySelectorAll('#mhCleanList input').forEach(function (i) { cleanTicks[i.getAttribute('data-path')] = i.checked; });
            box.innerHTML = '';
            if (r.Files && r.Files.length) {
                var all = h('label', { class: 'mh-check' }, [h('input', { type: 'checkbox', onchange: function (e) {
                    view.querySelectorAll('#mhCleanList input[data-path]').forEach(function (i) { i.checked = e.target.checked; });
                    el('mhCleanDelete').disabled = !cleanTicked().length;
                } }), ' Tick all that can be deleted']);
                box.appendChild(all);
                box.appendChild(h('div', { class: 'mh-scroll' }, [h('table', {}, r.Files.map(function (f) {
                    return h('tr', {}, [
                        h('td', {}, [f.CanDelete ? h('input', { type: 'checkbox', 'data-path': f.Path, checked: !!cleanTicks[f.Path], onchange: function () { el('mhCleanDelete').disabled = !cleanTicked().length; } }) : null]),
                        h('td', {}, [
                            h('div', { style: 'font-weight:600', text: String(f.OriginalPath || f.Path).split(/[\\/]/).pop() }),
                            f.CanDelete ? null : h('div', { text: 'Kept: its video is missing or empty, so this may be the only copy.' }),
                            h('div', { class: 'mh-path', text: f.Path })
                        ]),
                        h('td', { style: 'white-space:nowrap', text: f.Size })
                    ]);
                }))]));
            }
            el('mhCleanDelete').disabled = !!r.Running || !cleanTicked().length;
            clearTimeout(cleanTimer);
            if (r.Running) cleanTimer = setTimeout(loadClean, 2000);
        }
        function loadClean() { return getJson('MediaHealth/CleanBackups').then(drawClean, function () { }); }

        var logPath = '';
        function logQuery(whole) {
            return { Name: el('mhLogPick').value || '', Problems: el('mhLogShow').value === 'problems', HideDetails: el('mhLogHideDetails').checked, Whole: !!whole };
        }
        function logLabel(name) {
            var m = /^MediaHealth-([a-z]+-)?(\d{4})(\d\d)(\d\d)-(\d\d)(\d\d)(\d\d)/.exec(name);
            return m ? m[2] + '-' + m[3] + '-' + m[4] + ' ' + m[5] + ':' + m[6] + '  ' + (m[1] ? m[1].slice(0, -1) : 'check') : name;
        }
        function loadLog() {
            return getJson('MediaHealth/LogView', logQuery(false)).then(function (r) {
                var pick = el('mhLogPick');
                pick.innerHTML = '';
                (r.Logs || []).forEach(function (n) {
                    var o = document.createElement('option');
                    o.value = n; o.textContent = logLabel(n); o.selected = n === r.Name;
                    pick.appendChild(o);
                });
                logPath = r.Path || '';
                el('mhLogPath').textContent = logPath;
                var box = el('mhLogText');
                box.value = r.Text || '';
                box.scrollTop = box.scrollHeight;
                el('mhLogNote').textContent = r.Name ? (r.ProblemCount ? r.ProblemCount + (r.ProblemCount === 1 ? ' warning or error' : ' warnings or errors') + ' in this log.' : 'No warnings or errors in this log.') : '';
                el('mhLogCopyPath').disabled = el('mhLogDownload').disabled = !r.Name;
            }, function () { el('mhLogText').value = 'Could not load the log.'; });
        }
        function downloadLog() {
            var name = el('mhLogPick').value;
            if (!name) return;
            getJson('MediaHealth/LogView', logQuery(true)).then(function (r) {
                var url = URL.createObjectURL(new Blob([r.Text || ''], { type: 'text/plain' }));
                var a = document.createElement('a');
                a.href = url; a.download = r.Name || name;
                document.body.appendChild(a); a.click(); a.remove();
                setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
            }, function () { el('mhLogNote').textContent = 'Could not download the log.'; });
        }

        function loadUpdate() {
            return getJson('MediaHealth/Update').then(drawUpdate, function () { el('mhUpdate').textContent = 'Could not load the update status.'; });
        }

        // The backup folder is only asked for when backups go to one; with no backups there is nothing to keep either.
        function showBackupFields() {
            var mode = view.querySelector('[name=BackupMode]').value;
            el('mhBackupFolderField').style.display = mode === 'BackupFolder' ? '' : 'none';
            el('mhKeepBackupsField').style.display = mode === 'None' ? 'none' : '';
        }

        // "Start the check" shows what Emby really has for the task, and is only applied when it was changed here:
        // start times set by hand in Emby's Scheduled Tasks are otherwise left alone.
        var scheduleChanged = false;
        function showSchedule(r) {
            scheduleChanged = false;
            view.querySelector('[name=RunEvery]').value = r.RunEvery || '';
            view.querySelector('[name=RunAtHour]').value = r.RunAtHour;
            el('mhScheduleText').textContent = 'Now: ' + (r.Text || '');
            showRunAt();
        }
        function showRunAt() {
            var every = view.querySelector('[name=RunEvery]').value;
            el('mhRunAtField').style.display = every === 'Daily' || every === 'Weekly' ? '' : 'none';
        }

        // "Libraries to check": every box ticked is saved as "no choice", so a library added later is checked too.
        var librariesLoaded = false;
        function drawLibraries(list) {
            var box = el('mhLibraries');
            box.textContent = '';
            function arrow(text, title, row, up) {
                var b = document.createElement('button');
                b.type = 'button';
                b.className = 'mh-btn mh-small';
                b.textContent = text;
                b.title = title;
                b.addEventListener('click', function () {
                    var other = up ? row.previousElementSibling : row.nextElementSibling;
                    if (!other) return;
                    if (up) box.insertBefore(row, other); else box.insertBefore(other, row);
                });
                return b;
            }
            (Array.isArray(list) ? list : []).forEach(function (l) {
                var row = document.createElement('div');
                row.className = 'mh-librow';
                if (l.NotChecked) {
                    var no = document.createElement('span');
                    no.className = 'mh-help';
                    no.textContent = l.Name + (l.Holds ? ' (' + l.Holds + ')' : '') + ': not checked, MediaHealth looks at films and TV episodes only';
                    row.appendChild(no);
                    box.appendChild(row);
                    return;
                }
                var label = document.createElement('label');
                label.className = 'mh-check';
                var input = document.createElement('input');
                input.type = 'checkbox';
                input.className = 'mhLibrary';
                input.value = l.Id || l.Name;
                input.checked = !!l.Ticked;
                label.appendChild(input);
                label.appendChild(document.createTextNode(' ' + l.Name + (l.Holds ? ' (' + l.Holds + ')' : '')));
                if (l.Folders) {
                    var where = document.createElement('span');
                    where.className = 'mh-help';
                    where.textContent = '  ' + l.Folders;
                    label.appendChild(where);
                }
                row.appendChild(arrow('▲', 'Check this library earlier', row, true));
                row.appendChild(arrow('▼', 'Check this library later', row, false));
                row.appendChild(label);
                box.appendChild(row);
            });
            if (!Array.isArray(list) || !list.length) box.textContent = 'Emby lists no libraries.';
            librariesLoaded = true;
        }
        function chosenLibraries() {
            var all = Array.prototype.slice.call(view.querySelectorAll('.mhLibrary'));
            var ticked = all.filter(function (x) { return x.checked; });
            return ticked.length === all.length ? [] : ticked.map(function (x) { return x.value; });
        }

        function loadSettings() {
            api().getPluginConfiguration(pluginId).then(function (c) {
                var f = el('mhSettings');
                bools.forEach(function (k) { view.querySelector('[name=' + k + ']').checked = !!c[k]; });
                ints.concat(texts).forEach(function (k) { view.querySelector('[name=' + k + ']').value = c[k] == null ? '' : c[k]; });
                showBackupFields();
                getJson('MediaHealth/Libraries').then(drawLibraries, function () { el('mhLibraries').textContent = 'Could not load the libraries.'; });
                return getJson('MediaHealth/Schedule').then(showSchedule, function () { });
            });
        }

        el('mhSettings').addEventListener('submit', function (e) {
            e.preventDefault();
            loading.show();
            api().getPluginConfiguration(pluginId).then(function (c) {
                var f = el('mhSettings');
                bools.forEach(function (k) { c[k] = view.querySelector('[name=' + k + ']').checked; });
                ints.forEach(function (k) { c[k] = parseInt(view.querySelector('[name=' + k + ']').value, 10) || 0; });
                texts.forEach(function (k) { c[k] = view.querySelector('[name=' + k + ']').value; });
                if (c.BackupMode === 'BackupFolder' && !/^(\/|\\\\|[a-z]:[\\\/])/i.test((c.BackupFolder || '').trim())) {
                    loading.hide();
                    view.querySelectorAll('.mhSavedNote').forEach(function (x) { x.textContent = 'Not saved: fill in the full path of the backup folder, like D:\\Backups or /mnt/backups.'; });
                    return Promise.reject('nofolder');
                }
                // An emptied box used to be saved as 0, at which every sound counts as silent.
                if (!(c.SilentBelowDb <= -20)) {
                    loading.hide();
                    view.querySelectorAll('.mhSavedNote').forEach(function (x) { x.textContent = 'Not saved: "Counts as silent at or below" must be -20 dB or lower, like -50.'; });
                    return Promise.reject('nosilence');
                }
                if (librariesLoaded) {
                    var libs = chosenLibraries();
                    if (view.querySelectorAll('.mhLibrary').length && !view.querySelectorAll('.mhLibrary:checked').length) {
                        loading.hide();
                        view.querySelectorAll('.mhSavedNote').forEach(function (x) { x.textContent = 'Not saved: tick at least one library.'; });
                        return Promise.reject('nolib');
                    }
                    c.Libraries = libs;
                    c.LibraryOrder = Array.prototype.map.call(view.querySelectorAll('.mhLibrary'), function (x) { return x.value; });
                }
                var every = view.querySelector('[name=RunEvery]').value;
                var apply = scheduleChanged && !!every;
                if (apply) {
                    c.RunEvery = every;
                    c.RunAtHour = parseInt(view.querySelector('[name=RunAtHour]').value, 10) || 0;
                }
                return api().updatePluginConfiguration(pluginId, c).then(function () {
                    return apply ? post('MediaHealth/Schedule', {}).then(showSchedule) : null;
                });
            }).then(function () {
                loading.hide();
                view.querySelectorAll('.mhSavedNote').forEach(function (x) { x.textContent = 'Saved.'; });
            }, function (why) {
                loading.hide();
                if (why === 'nolib' || why === 'nofolder' || why === 'nosilence') return;
                view.querySelectorAll('.mhSavedNote').forEach(function (x) { x.textContent = 'Could not save.'; });
            });
        });

        view.querySelectorAll('.mh-tab').forEach(function (t) {
            t.addEventListener('click', function () {
                view.querySelectorAll('.mh-tab').forEach(function (x) { x.setAttribute('aria-selected', x === t ? 'true' : 'false'); });
                view.querySelectorAll('.mh-panel').forEach(function (p) { p.classList.toggle('mh-active', p.getAttribute('data-panel') === t.getAttribute('data-tab')); });
                if (t.getAttribute('data-tab') === 'logs') loadLog();
                if (t.getAttribute('data-tab') === 'backups') loadClean();
            });
        });
        view.querySelector('[name=BackupMode]').addEventListener('change', showBackupFields);
        ['RunEvery', 'RunAtHour'].forEach(function (k) {
            view.querySelector('[name=' + k + ']').addEventListener('change', function () { scheduleChanged = true; showRunAt(); });
        });
        ['mhLogPick', 'mhLogShow', 'mhLogHideDetails'].forEach(function (id) { el(id).addEventListener('change', loadLog); });
        el('mhLogReload').addEventListener('click', loadLog);
        function reportReady(on) { el('mhReportCopy').disabled = el('mhReportDownload').disabled = !on; }
        el('mhReportMake').addEventListener('click', function () {
            el('mhReportSaid').textContent = 'Working…';
            reportReady(false);
            post('MediaHealth/Report', { Path: el('mhReportPath').value, Note: el('mhReportNote').value, Scrub: el('mhReportScrub').checked }).then(function (r) {
                el('mhReportText').value = r.Text || '';
                el('mhReportSaid').textContent = r.Problem || (el('mhReportScrub').checked ? 'Names removed. Read it through before you post it.' : 'Names are in it.');
                reportReady(!!r.Text);
            }, function () { el('mhReportSaid').textContent = 'Could not make the report.'; });
        });
        el('mhReportCopy').addEventListener('click', function () {
            copyText(el('mhReportText').value).then(function () { el('mhReportSaid').textContent = 'Copied.'; }, function () { el('mhReportSaid').textContent = 'Could not copy: select the text and press Ctrl+C.'; });
        });
        el('mhReportDownload').addEventListener('click', function () {
            var url = URL.createObjectURL(new Blob([el('mhReportText').value], { type: 'text/plain' }));
            var a = document.createElement('a');
            a.href = url; a.download = 'MediaHealth-report.txt';
            document.body.appendChild(a); a.click(); a.remove();
            setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
        });
        el('mhCleanLook').addEventListener('click', function () { cleanTicks = {}; post('MediaHealth/CleanBackups', {}).then(drawClean); });
        el('mhCleanDelete').addEventListener('click', function () {
            var paths = cleanTicked();
            if (paths.length) post('MediaHealth/CleanBackups', { Paths: paths.join('\n'), Confirm: 'delete' }).then(drawClean);
        });
        el('mhLogDownload').addEventListener('click', downloadLog);
        el('mhLogCopyPath').addEventListener('click', function () {
            if (logPath) copyText(logPath).then(function () { el('mhLogNote').textContent = 'Copied. The file is on the Emby server.'; }, function () { el('mhLogNote').textContent = logPath; });
        });
        el('mhRun').addEventListener('click', function () { post('MediaHealth/Run', {}).then(draw); });
        el('mhStop').addEventListener('click', function () {
            el('mhStop').disabled = true;
            post('MediaHealth/Stop', {}).then(function (r) { draw(r); clearTimeout(timer); timer = setTimeout(refresh, 3000); });
        });
        el('mhRefresh').addEventListener('click', refresh);
        el('mhShowIgnored').addEventListener('change', refresh);
        el('mhRecheckAll').addEventListener('click', function () {
            if (!window.confirm('Read every file on the Problems list again? On a long list this takes hours. Stop ends it.')) return;
            post('MediaHealth/Fix', { Paths: '', Kind: '', Action: 'recheckall' }).then(draw);
        });
        el('mhUpdateCheck').addEventListener('click', function () { post('MediaHealth/Update', { Install: false }).then(drawUpdate); });
        el('mhUpdateInstall').addEventListener('click', function () { post('MediaHealth/Update', { Install: true }).then(drawUpdate); });

        view.addEventListener('viewshow', function () { loadSettings(); refresh(); loadUpdate(); });
        view.addEventListener('viewhide', function () { clearTimeout(timer); clearTimeout(updateTimer); var l = document.getElementById('mhShapeLayer'); if (l) l.parentNode.removeChild(l); Object.keys(shapePreviews).forEach(function (k) { shapePreviews[k].big = false; }); });
    };
});
