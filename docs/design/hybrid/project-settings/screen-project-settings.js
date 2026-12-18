/* Project settings → General: компактний список налаштувань (рядок = налаштування).
   Було: п'ять розділів «пояснення + велика кнопка». Стало: три групи, рядок = підпис · значення · статус · Change…,
   пояснення — у діалозі чи підказці «?». Адреса: #/admin/projects/P07131100/settings?tab=general
   Діалоги: ?dialog=period | window | window-default | owner | stream | rollover | notify.  Лише демо-дані, без сервера. */
(function (E) {
  'use strict';
  var h = E.h, D = E.data;

  E.css('ps', '\
    .ps-group{border:1px solid var(--border);border-radius:var(--r2);background:var(--surface);overflow:hidden}\
    .ps-group+.ps-group{margin-top:var(--s2)}\
    .ps-tbl{width:100%;border-collapse:collapse;font-size:var(--fs-sm)}.ps-tbl th,.ps-tbl td{padding:var(--s1) var(--s2);border-bottom:1px solid var(--border);text-align:left}.ps-tbl th{color:var(--muted);font-size:var(--fs-xs);font-weight:600}\
    .ps-gh{padding:var(--s2) var(--s4);background:var(--sunken);border-bottom:1px solid var(--border);font-size:var(--fs-xs);font-weight:600;letter-spacing:.04em;text-transform:uppercase;color:var(--muted)}\
    .ps-row{display:grid;grid-template-columns:220px minmax(0,1fr) 150px 96px;align-items:center;gap:var(--s3);min-height:calc(var(--ctl) + var(--s3));padding:var(--s1) var(--s4)}\
    .ps-row+.ps-row{border-top:1px solid var(--border)}\
    .ps-l{display:flex;align-items:center;gap:var(--s1);font-weight:500}\
    .ps-v{min-width:0}.ps-v small{display:block;color:var(--muted);font-size:var(--fs-xs)}\
    .ps-chip{display:inline-flex;align-items:center;gap:var(--s1);padding:0 var(--s2);height:20px;border:1px solid var(--border-strong);border-radius:20px;font-size:var(--fs-xs);color:var(--muted);white-space:nowrap}\
    .ps-chip.warn{border-color:var(--warning);color:var(--warning);background:var(--warning-soft)}\
    .ps-act{display:flex;justify-content:flex-end}.ps-act .btn{width:100%}\
    .ps-why{margin:0 0 var(--s3);color:var(--muted)}\
    .ps-cmp{display:grid;grid-template-columns:auto 1fr 1fr;gap:var(--s1) var(--s3);padding:var(--s3);background:var(--sunken);border-radius:var(--r1);font-size:var(--fs-sm)}\
    .ps-cmp b{font-weight:600}.ps-cmp .ps-h{color:var(--muted);font-size:var(--fs-xs)}\
    .ps-opt{display:flex;gap:var(--s2);align-items:flex-start;padding:var(--s2) 0}\
    .ps-opt small{display:block;color:var(--muted)}\
    .ps-list{border:1px solid var(--border);border-radius:var(--r1)}.ps-list>div{padding:var(--s2) var(--s3);display:flex;justify-content:space-between}\
    @media (max-width:900px){.ps-row{grid-template-columns:1fr auto}.ps-row .ps-v{grid-column:1/-1;order:3}.ps-row .ps-s{display:none}}');

  var MON = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
  var S = { period: { mode: 'auto', pinned: '2026-11', reason: 'closed month being corrected' }, arch: { mark: true, night: true }, off: { mode: 'own', days: 90 }, sysDays: 60, reopen: true, owner: 'land-owner',
    strict: false, tz: 'Asia/Atyrau', roll: { mode: 'system', on: false, days: 60 }, sysRoll: { on: false, days: 60 }, recipients: [] };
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
            row({ id: 'period', label: 'Current period', dlg: 'period', value: pc, sub: S.period.mode === 'auto' ? null : 'Pinned: ' + S.period.reason, chip: S.period.mode === 'auto' ? 'Automatic by date' : 'Pinned', warn: S.period.mode !== 'auto',
              help: 'The period new documents and the Documents screen open on. Automatic follows the earliest open month; pinning keeps one period until you go back to automatic. It does not open or close any month.' }),
            row({ id: 'window', label: 'Project window', dlg: 'window', value: 'Jan 1 – Dec 31, 2026', sub: 'Last day ' + lastDay(),
              chip: S.off.mode === 'own' ? 'Own: ' + S.off.days + ' days' : 'System: ' + S.sysDays + ' days',
              help: 'Runs from the start of the project year to its end plus a number of days. Inside the window late edits and recalculation are allowed.' }),
            row({ id: 'owner', label: 'Project owner', dlg: 'owner', value: S.owner, chip: 'Responsible person',
              help: 'The person responsible for the project. Receives year-end notices.' }),
            row({ id: 'window-default', label: 'Window system default', dlg: 'window-default', value: S.sysDays + ' days · reopen closed months ' + (S.reopen ? 'on' : 'off'), chip: 'All projects',
              help: 'The number of days for every project set to “As in the system”, and automatic reopening of closed months after the year ends.' })]),
          group('Close policy', [
            row({ id: 'policies', label: 'Period close policies', dlg: 'policies', value: '3 policies · 1 per template rule', action: 'Manage…', chip: 'Per template',
              help: 'Open, grace and hard-close offsets per policy, and the per-template timeline of periods with “Change rule”. Opens the full policy manager.' })]),
          group('Year end', [
            row({ id: 'rollover', label: 'Next-year project', dlg: 'rollover', value: rollOn() ? 'Draft created ' + rollDays() + ' days before year end' : 'Not created automatically', sub: S.roll.mode === 'system' ? 'As in the system' : 'Own setting',
              chip: rollOn() ? 'On · ' + rollDays() + ' days' : 'Off',
              help: 'Before the year ends the system can create next year’s project as a draft: settings, templates, routes, access and stream bindings are copied; documents and data are not.' }),
            row({ id: 'notify', label: 'Rollover recipients', dlg: 'notify', value: S.recipients.length ? S.recipients.join(', ') : 'The project owner', sub: S.recipients.length ? null : 'Notified now — no list set, so the owner', chip: S.recipients.length + ' recipients', action: 'Edit…',
              help: 'Who gets an e-mail and a “My tasks” item when the next-year draft is created. An empty list means the system default, and for that the project owner.' }),
            row({ id: 'rollover-default', label: 'Rollover system default', dlg: 'rollover-default', value: (S.sysRoll.on ? 'On' : 'Off') + ' · ' + S.sysRoll.days + ' days before year end', chip: 'All projects',
              help: 'Master switch, days before year end, reminder, and default recipients for every project set to “As in the system”.' })]),
          group('Time zone and archive', [
            row({ id: 'tz', label: 'Site time zone (IANA)', dlg: 'tz', value: S.tz, chip: 'Draft only',
              help: 'Fixed once any period has left “Scheduled”; only a draft project can change it.' }),
            row({ id: 'archive', label: 'Archive settings', dlg: 'archive', value: 'Auto-mark ' + (S.arch.mark ? 'on' : 'off') + ' · nightly transfer ' + (S.arch.night ? 'on' : 'off'), chip: 'All projects',
              help: 'System-wide: automatic archive marking and the nightly move of archived projects.' })]),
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
        var rs0 = reasonField(), mode = S.period.mode, pk = E.PeriodPicker({ id: 'ps-pin', value: S.period.pinned });
        E.Dialog({ id: 'ps-period', title: 'Current period', narrow: true, body: function (b) {
          b.appendChild(why('Automatic follows today’s date (December 2026). Pin a period to keep documents opening on it, for example while a closed month is being corrected.'));
          E.append(b, [opt('pm', 'ps-pm-auto', 'Automatic by date', 'Currently December 2026', mode === 'auto', function () { mode = 'auto'; }), opt('pm', 'ps-pm-pin', 'Pin a period', null, mode === 'pin', function () { mode = 'pin'; }), pk, rs0]); },
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', onClick: function () { if (mode === 'pin' && !need(rs0)) return false; S.period = { mode: mode, pinned: pk.value() || S.period.pinned, reason: rs0.input.value }; saved('Current period saved'); } }] }); });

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
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', id: 'ps-window-save', onClick: function () { if (!need(rs)) return false; S.off = { mode: m, days: +n.value || 0 }; saved('Project window saved · last day ' + lastDay()); } }] }); });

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
        E.Dialog({ id: 'ps-notify', title: 'Rollover recipients', narrow: true, body: function (b) { E.append(b, [why('These people get an e-mail when the next-year draft is created or fails. Notified now — with an empty list: the project owner.'), list, email]); draw(); },
          footer: [{ label: 'Save recipients', variant: 'ghost' }, { label: 'Add a user', variant: 'primary', keepOpen: true, onClick: function () { var v = email.value.trim(); if (!/.+@.+/.test(v)) { email.setError('Enter an e-mail address'); return false; } S.recipients.push(v); email.value = ''; draw(); paint(body); } }] }); });

      ctx.dialog('policies', function () {
        E.Dialog({ id: 'ps-policies', title: 'Period close policies', wide: true, body: function (b) {
          b.appendChild(why('Unchanged by this redesign: the same policy manager as today. Each policy sets when a month opens, how long grace lasts and when it hard-closes; the timeline below shows the periods of one template and lets you change its rule.'));
          b.appendChild(h('table', { class: 'ps-tbl' }, h('thead', h('tr', ['Policy', 'Open', 'Grace', 'Hard close', ''].map(function (x) { return h('th', x); }))),
            h('tbody', [['Standard monthly', 'day 1', '+5 days', '+10 days'], ['Quarterly reporting', 'day 1', '+10 days', '+20 days'], ['Year-end', 'day 1', '+15 days', '+30 days']].map(function (r) { return h('tr', r.map(function (x) { return h('td', x); }), h('td', E.Button({ label: 'Edit', size: 'sm' }))); }))));
          b.appendChild(h('div', { class: 'ps-why' }, 'Timeline per template (periods, “Change rule”) appears here exactly as in the live manager.'));
        }, footer: [{ label: 'New policy', icon: 'plus', align: 'left' }, { label: 'Close', variant: 'primary' }] }); });

      ctx.dialog('rollover-default', function () {
        var on = E.Switch({ id: 'ps-rd-on', label: 'Create next-year drafts automatically', checked: S.sysRoll.on }), n = E.Input({ id: 'ps-rd-days', label: 'Days before year end', type: 'number', value: S.sysRoll.days, suffix: 'days' }), rm = E.Input({ id: 'ps-rd-rem', label: 'Reminder days', type: 'number', value: 7, suffix: 'days' });
        E.Dialog({ id: 'ps-rolldef', title: 'Rollover system default', body: function (b) { E.append(b, [why('Applies to every project set to “As in the system”; a project’s own value wins. Default recipients are edited in the same dialog, as today.'), on, h('div', { class: 'form-grid' }, n, rm)]); },
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', onClick: function () { S.sysRoll = { on: on.input.checked, days: +n.value || 0 }; saved('Rollover default saved'); } }] }); });

      ctx.dialog('tz', function () {
        var z = E.Select({ id: 'ps-tz', label: 'Time zone', options: ['Asia/Atyrau', 'Asia/Almaty', 'Asia/Aqtau', 'Europe/Moscow'], value: S.tz });
        E.Dialog({ id: 'ps-tzd', title: 'Site time zone', narrow: true, body: function (b) { E.append(b, [why('Fixed once any period has left “Scheduled”. Only a draft project can change it; for an active project this row has no Change button and shows the note “fixed”.'), z]); },
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Change', variant: 'primary', onClick: function () { S.tz = z.value || z.input.value; saved('Time zone changed'); } }] }); });

      ctx.dialog('archive', function () {
        var m = E.Switch({ id: 'ps-ar-mark', label: 'Mark projects archived automatically', checked: S.arch.mark }), nt = E.Switch({ id: 'ps-ar-night', label: 'Nightly transfer of archived projects', checked: S.arch.night });
        E.Dialog({ id: 'ps-arch', title: 'Archive settings', narrow: true, body: function (b) { E.append(b, [why('System-wide: applies to all projects.'), m, nt]); },
          footer: [{ label: 'Cancel', variant: 'ghost' }, { label: 'Save', variant: 'primary', onClick: function () { S.arch = { mark: m.input.checked, night: nt.input.checked }; saved('Archive settings saved'); } }] }); });
    } });

  E.flow('ps-general', { group: 'Configure', title: 'Project settings: General — compact list', actor: 'Project owner',
    steps: [{ label: 'General tab (grouped list)', href: '#/admin/projects/P07131100/settings?tab=general' },
      { label: 'Change project window (explanation in dialog)', href: '#/admin/projects/P07131100/settings?tab=general&dialog=window' },
      { label: 'Next-year project', href: '#/admin/projects/P07131100/settings?tab=general&dialog=rollover' },
      { label: 'Close policies (existing manager)', href: '#/admin/projects/P07131100/settings?tab=general&dialog=policies' },
      { label: 'Rollover recipients', href: '#/admin/projects/P07131100/settings?tab=general&dialog=notify' },
      { label: 'Dark theme', href: '#/admin/projects/P07131100/settings?tab=general&theme=dark' }] });
})(window.ECR);
