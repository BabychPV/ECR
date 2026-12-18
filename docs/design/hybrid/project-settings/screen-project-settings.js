/* Project settings → General: компактний список налаштувань (рядок = налаштування).
   Було: п'ять розділів «пояснення + велика кнопка». Стало: три групи, рядок = підпис · значення · статус · Change…,
   пояснення — у діалозі чи підказці «?». Адреса: #/admin/projects/P07131100/settings?tab=general
   Діалоги: ?dialog=period | window | window-default | owner | stream | rollover | notify.  Лише демо-дані, без сервера. */
(function (E) {
  'use strict';
  var h = E.h, D = E.data;

  E.css('ps', '\
    .ps-group{border:1px solid var(--border);border-radius:var(--r2);background:var(--surface);overflow:hidden}\
    .ps-group+.ps-group{margin-top:var(--s3)}\
    .ps-gh{padding:var(--s2) var(--s4);background:var(--sunken);border-bottom:1px solid var(--border);font-size:var(--fs-xs);font-weight:600;letter-spacing:.04em;text-transform:uppercase;color:var(--muted)}\
    .ps-row{display:grid;grid-template-columns:220px minmax(0,1fr) 150px auto;align-items:center;gap:var(--s3);min-height:calc(var(--ctl) + var(--s4));padding:var(--s2) var(--s4)}\
    .ps-row+.ps-row{border-top:1px solid var(--border)}\
    .ps-l{display:flex;align-items:center;gap:var(--s1);font-weight:500}\
    .ps-v{min-width:0}.ps-v small{display:block;color:var(--muted);font-size:var(--fs-xs)}\
    .ps-chip{display:inline-flex;align-items:center;gap:var(--s1);padding:0 var(--s2);height:20px;border:1px solid var(--border-strong);border-radius:20px;font-size:var(--fs-xs);color:var(--muted);white-space:nowrap}\
    .ps-chip.warn{border-color:var(--warning);color:var(--warning);background:var(--warning-soft)}\
    .ps-act{display:flex;gap:var(--s1);justify-content:flex-end}\
    .ps-why{margin:0 0 var(--s3);color:var(--muted)}\
    .ps-cmp{display:grid;grid-template-columns:auto 1fr 1fr;gap:var(--s1) var(--s3);padding:var(--s3);background:var(--sunken);border-radius:var(--r1);font-size:var(--fs-sm)}\
    .ps-cmp b{font-weight:600}.ps-cmp .ps-h{color:var(--muted);font-size:var(--fs-xs)}\
    .ps-opt{display:flex;gap:var(--s2);align-items:flex-start;padding:var(--s2) 0}\
    .ps-opt small{display:block;color:var(--muted)}\
    .ps-list{border:1px solid var(--border);border-radius:var(--r1)}.ps-list>div{padding:var(--s2) var(--s3);display:flex;justify-content:space-between}\
    @media (max-width:900px){.ps-row{grid-template-columns:1fr auto}.ps-row .ps-v{grid-column:1/-1;order:3}.ps-row .ps-s{display:none}}');

  var MON = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
  var S = { period: { mode: 'auto', pinned: '2026-11' }, off: { mode: 'own', days: 90 }, sysDays: 60, reopen: true, owner: 'land-owner',
    strict: false, roll: { mode: 'system', on: false, days: 60 }, sysRoll: { on: false, days: 60 }, recipients: [] };
  function days() { return S.off.mode === 'system' ? S.sysDays : S.off.days; }
  function lastDay() { var d = new Date(Date.UTC(2026, 11, 31 + days())); return MON[d.getUTCMonth()] + ' ' + d.getUTCDate() + ', ' + d.getUTCFullYear(); }
  function rollOn() { return S.roll.mode === 'system' ? S.sysRoll.on : S.roll.mode === 'on'; }
  function rollDays() { return S.roll.mode === 'system' ? S.sysRoll.days : S.roll.days; }

  E.screen('/admin/projects/:id/settings', { title: 'Project settings', icon: 'sliders', navPath: '/admin/periods', example: '/admin/projects/P07131100/settings?tab=general',
    crumbs: function (ctx) { return [{ label: 'Projects', href: '#/admin/periods' }, { label: D.project.name }, { label: 'Settings' }]; },
    render: function (el, ctx) {
      var page = h('div', { class: 'page narrow' });
      el.appendChild(page);
      page.appendChild(E.PageHeader({ ctx: ctx, id: 'ps-head', title: 'Project settings', subtitle: D.project.name + ' · ' + D.project.id, back: false }));

      function hint(title, text) { return E.Button({ label: 'About ' + title, iconOnly: true, icon: 'help', variant: 'ghost', size: 'sm', onClick: function (e, b) { E.Popover(b, { title: title, content: text, width: 300 }); } }); }
      function row(o) {
        var more = o.more ? E.Menu({ label: 'More', iconOnly: true, icon: 'more', id: o.id + '-more', align: 'right', items: o.more }) : null;
        return h('div', { class: 'ps-row', id: 'ps-' + o.id },
          h('div', { class: 'ps-l' }, o.label, hint(o.label, o.help)),
          h('div', { class: 'ps-v' }, o.value, o.sub ? h('small', o.sub) : null),
          h('div', { class: 'ps-s' }, h('span', { class: 'ps-chip' + (o.warn ? ' warn' : '') }, o.chip)),
          h('div', { class: 'ps-act' }, E.Button({ label: o.action || 'Change…', id: 'ps-' + o.id + '-change', onClick: function () { ctx.openDialog(o.dlg); } }), more));
      }
      function group(title, rows) { return h('section', { class: 'ps-group', 'aria-label': title }, h('div', { class: 'ps-gh' }, title), rows); }

      function paint(host) {
        host.textContent = '';
        var pc = S.period.mode === 'auto' ? 'December 2026' : MON[+S.period.pinned.slice(5) - 1] + ' ' + S.period.pinned.slice(0, 4);
        E.append(host, [
          group('Periods', [
            row({ id: 'period', label: 'Current period', dlg: 'period', value: pc, chip: S.period.mode === 'auto' ? 'Automatic by date' : 'Pinned', warn: S.period.mode !== 'auto',
              help: 'The period new documents and the Documents screen open on. Automatic follows today’s date; pinning keeps one period until you switch back.' }),
            row({ id: 'window', label: 'Project window', dlg: 'window', value: 'Jan 1 – Dec 31, 2026', sub: 'Last day ' + lastDay(),
              chip: S.off.mode === 'own' ? 'Own: ' + S.off.days + ' days' : 'System: ' + S.sysDays + ' days',
              help: 'Runs from the start of the project year to its end plus a number of days. Inside the window late edits and recalculation are allowed.' }),
            row({ id: 'owner', label: 'Project owner', dlg: 'owner', value: S.owner, chip: 'Responsible person',
              help: 'The person responsible for the project. Receives year-end notices.' })]),
          group('Year end', [
            row({ id: 'rollover', label: 'Next-year project', dlg: 'rollover', value: rollOn() ? 'Draft created ' + rollDays() + ' days before year end' : 'Not created automatically', sub: S.roll.mode === 'system' ? 'As in the system' : 'Own setting',
              chip: rollOn() ? 'On · ' + rollDays() + ' days' : 'Off',
              help: 'Before the year ends the system can create next year’s project as a draft: settings, templates, routes, access and stream bindings are copied; documents and data are not.' }),
            row({ id: 'notify', label: 'Rollover notifications', dlg: 'notify', value: S.recipients.length ? S.recipients.join(', ') : 'No recipients', chip: S.recipients.length + ' recipients',
              help: 'People who get an e-mail when the next-year draft is created or fails.' })]),
          group('PI data', [
            row({ id: 'stream', label: 'Strict PI stream rules', dlg: 'stream', value: S.strict ? 'One stream = one facility' : 'Not enforced', chip: S.strict ? 'On' : 'Off',
              help: 'When on, one stream belongs to one facility: it cannot be linked together with another project whose dates overlap or whose time zone differs. Reference streams are not checked.' })])]);
      }
      var body = h('div', { id: 'ps-general' });
      var tabs = E.Tabs({ id: 'ps-tabs', ctx: ctx, tabs: [
        { id: 'templates', label: 'Templates', render: function (p) { p.appendChild(E.Banner({ tone: 'info', text: 'Templates tab is unchanged by this mockup.' })); } },
        { id: 'general', label: 'General', render: function (p) { p.appendChild(body); paint(body); } }], active: 'general' });
      page.appendChild(tabs);
      function saved(msg) { paint(body); E.Toast(msg, 'success'); }

      function why(t) { return h('p', { class: 'ps-why' }, t); }
      function opt(name, id, label, small, checked, on) {
        var r = h('input', { type: 'radio', name: name, id: id, checked: checked, on: { change: on } });
        return h('label', { class: 'ps-opt', for: id }, r, h('span', h('b', { class: 't-sb' }, label), small ? h('small', small) : null));
      }
      function reasonField() { return E.Textarea({ id: 'ps-reason', label: 'Reason', rows: 2, required: true, hint: 'Written to the audit trail.' }); }
      function need(f) { if (!f.input.value.trim()) { f.setError('Say why — it is kept in the audit trail'); f.input.focus(); return false; } return true; }

      ctx.dialog('period', function () {
        var mode = S.period.mode, pk = E.PeriodPicker({ id: 'ps-pin', value: S.period.pinned });
        E.Dialog({ id: 'ps-period', title: 'Current period', narrow: true, body: function (b) {
          b.appendChild(why('Automatic follows today’s date (December 2026). Pin a period to keep documents opening on it, for example while a closed month is being corrected.'));
          E.append(b, [opt('pm', 'ps-pm-auto', 'Automatic by date', 'Currently December 2026', mode === 'auto', function () { mode = 'auto'; }), opt('pm', 'ps-pm-pin', 'Pin a period', null, mode === 'pin', function () { mode = 'pin'; }), pk]); },
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', onClick: function () { S.period = { mode: mode === 'auto' ? 'auto' : 'pin', pinned: pk.value() || S.period.pinned }; if (mode === 'pin') S.period.mode = 'pin'; saved('Current period saved'); } }] }); });

      ctx.dialog('window', function () {
        var m = S.off.mode, n = E.Input({ id: 'ps-days', label: 'Days after the year ends', type: 'number', value: S.off.days, suffix: 'days', hint: '0–365. How long the window stays open after the project year ends.' });
        var rs = reasonField(), cmp = h('div', { class: 'ps-cmp' });
        function sim() { var keep = S.off.mode, kd = S.off.days; S.off.mode = m; S.off.days = +n.value || 0; var after = lastDay(); S.off.mode = keep; S.off.days = kd; return after; }
        function upd() { cmp.textContent = ''; E.append(cmp, [h('span'), h('span', { class: 'ps-h' }, 'Now'), h('span', { class: 'ps-h' }, 'After saving'), h('span', 'Days'), h('b', String(days())), h('b', String(m === 'system' ? S.sysDays : (+n.value || 0))), h('span', 'Last day'), h('b', lastDay()), h('b', sim())]); n.hidden = m === 'system'; }
        E.Dialog({ id: 'ps-window', title: 'Change project window', body: function (b) {
          b.appendChild(why('The window runs from Jan 1, 2026 to Dec 31, 2026 plus a number of days. Inside the window late edits and recalculation are allowed; after it the project is read-only.'));
          E.append(b, [opt('wm', 'ps-wm-sys', 'As in the system', S.sysDays + ' days — follows the system default', m === 'system', function () { m = 'system'; upd(); }),
            opt('wm', 'ps-wm-own', 'Own number of days', null, m === 'own', function () { m = 'own'; upd(); }), n, h('div', { class: 'stack gap-2' }, h('b', { class: 't-sb' }, 'What changes'), cmp), rs]);
          n.input.addEventListener('input', upd); upd(); },
          footer: [{ label: 'System default for all projects…', icon: 'globe', variant: 'ghost', align: 'left', id: 'ps-window-default', onClick: function () { setTimeout(function () { ctx.openDialog('window-default'); }, 0); } }, { label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', id: 'ps-window-save', onClick: function () { if (!need(rs)) return false; S.off = { mode: m, days: +n.value || 0 }; saved('Project window saved · last day ' + lastDay()); } }] }); });

      ctx.dialog('window-default', function () {
        var n = E.Input({ id: 'ps-def-days', label: 'Days for “As in the system”', type: 'number', value: S.sysDays, suffix: 'days' }), re = E.Switch({ id: 'ps-def-reopen', label: 'Reopen closed months after the year ends', checked: S.reopen, hint: 'Closed months open again for the days above, so late corrections stay possible.' }), rs = reasonField();
        E.Dialog({ id: 'ps-wdef', title: 'System default for all projects', body: function (b) { b.appendChild(why('Applies to every project whose window is set to “As in the system”. Other projects keep their own number of days.')); E.append(b, [n, re, rs]); },
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', onClick: function () { if (!need(rs)) return false; S.sysDays = +n.value || 0; S.reopen = re.input.checked; saved('System default saved'); } }] }); });

      ctx.dialog('owner', function () {
        var o = E.Select({ id: 'ps-owner', label: 'Owner', options: ['land-owner', 'm.tulegenov', 'a.serikova', 'd.nurlan'], value: S.owner });
        E.Dialog({ id: 'ps-owner-dlg', title: 'Project owner', narrow: true, body: function (b) { E.append(b, [why('Assign the person responsible for the project.'), o]); },
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', onClick: function () { S.owner = o.value || o.input.value; saved('Owner saved'); } }] }); });

      ctx.dialog('stream', function () {
        var sw = E.Switch({ id: 'ps-strict', label: 'Strict PI stream rules', checked: S.strict });
        E.Dialog({ id: 'ps-stream', title: 'Strict PI stream rules', narrow: true, body: function (b) { E.append(b, [why('One stream belongs to one facility. A stream cannot be linked to this project together with another project whose dates overlap or whose time zone differs. Reference streams are not checked.'), sw]); },
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', onClick: function () { S.strict = sw.input.checked; saved('PI stream rules saved'); } }] }); });

      ctx.dialog('rollover', function () {
        var m = S.roll.mode, d = E.Input({ id: 'ps-roll-days', label: 'Create the draft before year end', type: 'number', value: S.roll.days, suffix: 'days' });
        function upd() { d.hidden = m === 'system'; }
        E.Dialog({ id: 'ps-roll', title: 'Next-year project', body: function (b) {
          b.appendChild(why('Before the year ends the system creates next year’s project as a draft: settings, templates, approval routes, access and stream bindings are copied; documents and data are not.'));
          E.append(b, [opt('rm', 'ps-rm-sys', 'As in the system', (S.sysRoll.on ? 'On' : 'Off') + ', ' + S.sysRoll.days + ' days', m === 'system', function () { m = 'system'; upd(); }),
            opt('rm', 'ps-rm-on', 'On for this project', null, m === 'on', function () { m = 'on'; upd(); }), opt('rm', 'ps-rm-off', 'Off for this project', null, m === 'off', function () { m = 'off'; upd(); }), d]); upd(); },
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', onClick: function () { S.roll = { mode: m, on: m === 'on', days: +d.value || 0 }; saved('Next-year setting saved'); } }] }); });

      ctx.dialog('notify', function () {
        var list = h('div', { class: 'ps-list' }), email = E.Input({ id: 'ps-mail', label: 'Add recipient', type: 'email', placeholder: 'name@company.kz' });
        function draw() { list.textContent = ''; if (!S.recipients.length) list.appendChild(h('div', { class: 'muted' }, 'No recipients yet')); S.recipients.forEach(function (r, i) { list.appendChild(h('div', h('span', r), E.Button({ label: 'Remove ' + r, iconOnly: true, icon: 'x', variant: 'ghost', size: 'sm', onClick: function () { S.recipients.splice(i, 1); draw(); paint(body); } }))); }); }
        E.Dialog({ id: 'ps-notify', title: 'Rollover notifications', narrow: true, body: function (b) { E.append(b, [why('These people get an e-mail when the next-year draft is created or fails. With an empty list only the project owner is told.'), list, email]); draw(); },
          footer: [{ label: 'Done', variant: 'ghost' }, { label: 'Add', variant: 'primary', keepOpen: true, onClick: function () { var v = email.value.trim(); if (!/.+@.+/.test(v)) { email.setError('Enter an e-mail address'); return false; } S.recipients.push(v); email.value = ''; draw(); paint(body); } }] }); });
    } });

  E.flow('ps-general', { group: 'Configure', title: 'Project settings: General — compact list', actor: 'Project owner',
    steps: [{ label: 'General tab (grouped list)', href: '#/admin/projects/P07131100/settings?tab=general' },
      { label: 'Change project window (explanation in dialog)', href: '#/admin/projects/P07131100/settings?tab=general&dialog=window' },
      { label: 'Next-year project', href: '#/admin/projects/P07131100/settings?tab=general&dialog=rollover' },
      { label: 'Dark theme', href: '#/admin/projects/P07131100/settings?tab=general&theme=dark' }] });
})(window.ECR);
