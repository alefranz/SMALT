import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { defineConfig } from 'vitepress'

const docsDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const repoRoot = path.resolve(docsDir, '..')
const repoBlobBase = 'https://github.com/alefranz/SMALT/blob/main'
const repoTreeBase = 'https://github.com/alefranz/SMALT/tree/main'

function githubSlugify(str: string): string {
  return str
    .trim()
    .toLowerCase()
    .replace(/[^\p{L}\p{N}\s-]/gu, '')
    .replace(/\s/g, '-')
}

function rewriteRelativeRepoHref(href: string, sourceFilePath: string): string {
  if (
    !href ||
    href.startsWith('http://') ||
    href.startsWith('https://') ||
    href.startsWith('#') ||
    href.startsWith('mailto:') ||
    href.startsWith('/')
  ) {
    return href
  }

  const hashIndex = href.indexOf('#')
  const rawPath = hashIndex >= 0 ? href.slice(0, hashIndex) : href
  const hash = hashIndex >= 0 ? href.slice(hashIndex) : ''
  if (!rawPath) {
    return href
  }

  const absTarget = path.resolve(path.dirname(sourceFilePath), rawPath)
  const relToDocs = path.relative(docsDir, absTarget)
  if (!relToDocs.startsWith('..') && !path.isAbsolute(relToDocs)) {
    return href
  }

  const relToRepo = path.relative(repoRoot, absTarget).split(path.sep).join('/')
  if (relToRepo.startsWith('..') || path.isAbsolute(relToRepo)) {
    return href
  }

  const isDir = fs.existsSync(absTarget) && fs.statSync(absTarget).isDirectory()
  const base = isDir ? repoTreeBase : repoBlobBase
  return `${base}/${relToRepo}${hash}`
}

export default defineConfig({
  base: '/SMALT/',
  title: 'SMALT',
  description:
    'Spans and Metrics Assertion Library for Testing — minimal .NET 10 testing library for OpenTelemetry spans and metrics.',
  cleanUrls: true,
  lastUpdated: true,
  appearance: true,
  srcExclude: ['**/node_modules/**'],

  head: [
    ['link', { rel: 'icon', type: 'image/png', href: '/SMALT/logo.png' }],
    ['meta', { name: 'theme-color', content: '#2d5be3' }]
  ],

  markdown: {
    theme: {
      light: 'github-light',
      dark: 'github-dark'
    },
    anchor: {
      slugify: githubSlugify
    },
    headers: {
      slugify: githubSlugify
    },
    config(md) {
      md.core.ruler.push('rewrite_repo_links', (state) => {
        const sourcePath = state.env?.path ?? state.env?.realPath
        if (!sourcePath) {
          return
        }

        for (const token of state.tokens) {
          if (token.type === 'html_block' && token.content.includes('../logo_large.png')) {
            token.content = token.content.replaceAll('../logo_large.png', '/logo_large.png')
          }

          if (token.type === 'inline' && token.children) {
            for (const child of token.children) {
              if (child.type === 'link_open') {
                const href = child.attrGet('href')
                if (href) {
                  const rewritten = rewriteRelativeRepoHref(href, sourcePath)
                  if (rewritten !== href) {
                    child.attrSet('href', rewritten)
                  }
                }
              } else if (
                child.type === 'html_inline' &&
                child.content.includes('../logo_large.png')
              ) {
                child.content = child.content.replaceAll(
                  '../logo_large.png',
                  '/logo_large.png'
                )
              }
            }
          }
        }
      })
    }
  },

  themeConfig: {
    logo: '/logo.png',
    siteTitle: 'SMALT',

    nav: [
      { text: 'Guide', link: '/guide' },
      { text: 'API Reference', link: '/api' },
      { text: 'For AI Agents', link: '/agents' },
      {
        text: 'Design',
        items: [
          { text: 'API Decisions', link: '/design/api-decision' },
          { text: 'Packaging', link: '/design/packaging' }
        ]
      },
      {
        text: 'v0.1.0',
        items: [
          { text: 'Release Notes', link: '/release-notes' },
          { text: 'Support Policy', link: '/support' },
          { text: 'NuGet Package', link: 'https://www.nuget.org/packages/SMALT/' }
        ]
      }
    ],

    sidebar: [
      {
        text: 'Documentation',
        items: [
          { text: 'Consumer Guide', link: '/guide' },
          { text: 'API Reference', link: '/api' },
          { text: 'Reference for AI Agents', link: '/agents' }
        ]
      },
      {
        text: 'Project',
        items: [
          { text: 'Support Policy & Limitations', link: '/support' },
          { text: 'Release Notes', link: '/release-notes' }
        ]
      },
      {
        text: 'Design Decisions',
        items: [
          { text: 'API Decisions', link: '/design/api-decision' },
          { text: 'Packaging Decisions', link: '/design/packaging' }
        ]
      }
    ],

    outline: {
      level: [2, 3],
      label: 'On this page'
    },

    search: {
      provider: 'local'
    },

    socialLinks: [{ icon: 'github', link: 'https://github.com/alefranz/SMALT' }],

    editLink: {
      pattern: 'https://github.com/alefranz/SMALT/edit/main/docs/:path',
      text: 'Edit this page on GitHub'
    },

    footer: {
      message: 'Released under the MIT License.',
      copyright: 'Copyright © 2026 Alessio Franceschelli'
    }
  }
})
