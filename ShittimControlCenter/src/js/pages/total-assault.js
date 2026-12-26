import { el, button, field, input, shortDate, confirmDialog, toast, emptyState } from '../ui.js';
import { api, targetAccount } from '../api.js';
import { gate, loadInto } from './_util.js';

const date = (s) => s ? shortDate(String(s).replace(' ', 'T')) : '-';

export default {
  id: 'total-assault',
  title: 'Total Assault',
  icon: 'bolt',
  needsTarget: true,

  mount(root) {
    return gate(root, { needServer: true, needTarget: true }, (root) => {
      const account = targetAccount();
      const pane = el('div', {});
      root.appendChild(pane);
      const refresh = () => loadInto(pane, () => api.totalAssault(account.serverId), (pane, data) => {
        const change = async (seasonId, control) => {
          const local = seasonId != null;
          const ok = await confirmDialog({
            title: local ? `Open season ${seasonId}` : 'Return to the calendar',
            confirmLabel: local ? 'Open season' : 'Use calendar',
            message: local ? `Open ranked Total Assault for ${account.nickname} for seven days? Changing seasons closes any current run.`
              : `Use the scheduled Total Assault season for ${account.nickname}? A change of season closes the current run.`,
          });
          if (!ok) return;
          control.disabled = true;
          try {
            await api.setTotalAssault(account.serverId, seasonId);
            toast(local ? `Season ${seasonId} is open` : 'Using the scheduled season', 'good');
            await refresh();
          } catch (err) {
            toast(err.message, 'bad');
            control.disabled = false;
          }
        };

        const calendar = button('Use calendar', { sm: true });
        calendar.addEventListener('click', () => change(null, calendar));
        const state = data.state === 'Close' ? 'Closed' : data.state;
        pane.appendChild(el('section.card', {},
          el('div.card-head', {}, el('span.tab-mark', {}), el('h3', { text: 'Ranked season' }), el('div.spacer', {}), data.localSeason ? calendar : null),
          el('div.card-body', {},
            el('div.row.wrap', {}, el('span.pill.blue', { text: data.localSeason ? 'Local season' : 'Calendar' }),
              el('b', { text: data.seasonId ? `Season ${data.seasonId} - ${state}` : state }),
              data.endsAt && data.state === 'Open' ? el('span.muted', { text: `Ends ${date(data.endsAt)}` }) : null),
            el('p.muted', { text: `Best score ${data.bestScore.toLocaleString()}  |  Total points ${data.totalScore.toLocaleString()}` }))));

        const search = input({ placeholder: 'Season or boss' });
        const rows = el('tbody', {});
        const table = el('table.tbl', {}, el('thead', {}, el('tr', {}, ...['Season', 'Boss', 'Original dates', ''].map(text => el('th', { text })))), rows);
        const noMatch = emptyState('No matching seasons');
        const list = data.seasons.map(s => {
          const open = button('Open', { variant: 'primary', sm: true });
          open.disabled = data.localSeason && data.seasonId === s.seasonId && data.state === 'Open';
          open.addEventListener('click', () => change(s.seasonId, open));
          const row = el('tr', {}, el('td', { text: String(s.seasonId) }), el('td', { text: s.boss }),
            el('td.muted', { text: `${date(s.start)} - ${date(s.end)}` }), el('td', {}, open));
          rows.appendChild(row);
          return [row, `${s.seasonId} ${s.boss}`.toLowerCase()];
        });
        const filter = () => {
          const q = search.value.trim().toLowerCase();
          let hits = 0;
          for (const [row, text] of list) {
            const show = text.includes(q);
            row.hidden = !show;
            if (show) hits++;
          }
          table.style.display = hits ? '' : 'none';
          noMatch.style.display = hits ? 'none' : '';
        };
        search.addEventListener('input', filter);
        pane.appendChild(el('section.card', { style: { marginTop: '14px' } },
          el('div.card-head', {}, el('span.tab-mark', {}), el('h3', { text: 'Seasons' })),
          el('div.card-body', {}, field('Find', search), el('div.list-scroll', {}, table, noMatch))));
        filter();
      });
      refresh();
    });
  },
};
