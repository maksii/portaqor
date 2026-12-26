// The default theme without its fonts, so that the site loads no font at all and uses those of the reader's computer.
import { h } from 'vue';
import DefaultTheme from 'vitepress/theme-without-fonts';
import { withBase } from 'vitepress';
import './style.css';

export default {
  extends: DefaultTheme,
  Layout: () => h(DefaultTheme.Layout, null, {
    'doc-after': () => h('aside', { class: 'notices', 'aria-label': 'Licences of this website' },
      h('a', { href: withBase('/third-party-notices.txt'), target: '_blank', rel: 'noopener' }, 'Third-party notices')),
  }),
};
