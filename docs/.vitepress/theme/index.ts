import DefaultTheme from 'vitepress/theme'
import type { Theme } from 'vitepress'
import AiSkillCallout from './AiSkillCallout.vue'
import './custom.css'

export default {
  extends: DefaultTheme,
  enhanceApp({ app }) {
    // The "an AI skill covers this" callout on the error-reference pages (jasperfx#1341)
    app.component('AiSkillCallout', AiSkillCallout)
  }
} satisfies Theme
