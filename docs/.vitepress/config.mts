import { defineConfig } from 'vitepress'
import { withMermaid } from 'vitepress-plugin-mermaid'
import blockEmbedPlugin from 'markdown-it-block-embed'

export default withMermaid(
  defineConfig({
    title: 'JasperFx',
    description: 'The foundational .NET library behind the Critter Stack',
    // Relative links to .cs source files (with optional #Lxxx anchors) are source
    // references, not doc pages — VitePress can't resolve them and fails the build.
    // Don't dead-link-check source-file links; doc-to-doc links are still validated.
    ignoreDeadLinks: [/\.cs(#.*)?$/],
    head: [
      ['link', { rel: 'icon', href: '/jasperfx-logo.png' }]
    ],

    themeConfig: {
      logo: '/jasperfx-logo.png',

      nav: [
        { text: 'Guide', link: '/guide/' },
        { text: 'Event Modeling', link: '/event-modeling/' },
        { text: 'Code Generation', link: '/codegen/' },
        { text: 'Command Line', link: '/cli/' },
        { text: 'Configuration', link: '/configuration/critter-stack-defaults' },
        { text: 'Search', link: '/search/' },
        {
          text: 'Ecosystem',
          items: [
            { text: 'Marten', link: 'https://martendb.io' },
            { text: 'Wolverine', link: 'https://wolverinefx.io' },
            { text: 'Weasel', link: 'https://weasel.jasperfx.net' },
            { text: 'Polecat', link: 'https://polecat.jasperfx.net' },
            { text: 'Fisher', link: 'https://fisher.jasperfx.net' },
            { text: 'GitHub', link: 'https://github.com/JasperFx/jasperfx' }
          ]
        },
        { text: 'Support Plans', link: 'https://jasperfx.net/support-plans/' }
      ],

      sidebar: [
        {
          text: 'Getting Started',
          collapsed: false,
          items: [
            { text: 'Introduction', link: '/guide/' },
            { text: 'Installation', link: '/guide/installation' },
            { text: 'Quick Start', link: '/guide/quickstart' }
          ]
        },
        {
          text: 'Event Modeling',
          collapsed: false,
          items: [
            { text: 'Overview', link: '/event-modeling/' },
            { text: 'Declaring the Model in Code', link: '/event-modeling/declaring' },
            { text: 'The Overlay', link: '/event-modeling/overlay' },
            { text: 'Hotspots', link: '/event-modeling/hotspots' },
            { text: 'Descriptors & the Wire', link: '/event-modeling/descriptors' }
          ]
        },
        {
          text: 'Event Sourcing',
          collapsed: false,
          items: [
            { text: 'Event Store Abstractions', link: '/events/' },
            { text: 'Unit Testing Handlers', link: '/events/unit-testing-handlers' },
            { text: 'Tagging Events for DCB', link: '/events/dcb-tags' },
            { text: 'Parking a Failing Identity', link: '/events/parked-identities' },
            { text: 'Rebuilding by Identity', link: '/events/rebuilding-by-identity' },
            { text: 'Releasing a Projection Version', link: '/events/projection-rollouts' },
            { text: 'Running a Projection in Several Shards', link: '/events/projection-shards' },
            { text: 'Projection Definitions and the CI Check', link: '/events/projection-definitions' },
            { text: 'Projection Switchovers', link: '/events/projection-switchover' },
            { text: 'ASP.NET Core Helpers', link: '/events/aspnetcore' }
          ]
        },
        {
          text: 'Code Generation',
          collapsed: false,
          items: [
            { text: 'Overview & Architecture', link: '/codegen/' },
            { text: 'Frames', link: '/codegen/frames' },
            { text: 'Variables', link: '/codegen/variables' },
            { text: 'MethodCall', link: '/codegen/method-call' },
            { text: 'Generated Types & Methods', link: '/codegen/generated-types' },
            { text: 'Built-in Frames', link: '/codegen/built-in-frames' },
            { text: 'CLI: codegen Command', link: '/codegen/cli' },
            { text: 'Pre-generating Codegen in Docker', link: '/codegen/docker' },
            { text: 'Publishing AOT', link: '/codegen/aot' },
            { text: 'Build Diagnostics', link: '/codegen/diagnostics' }
          ]
        },
        {
          text: 'Command Line',
          collapsed: false,
          items: [
            { text: 'Setup & Integration', link: '/cli/' },
            { text: 'Writing Commands', link: '/cli/writing-commands' },
            { text: 'Arguments & Flags', link: '/cli/arguments-flags' },
            { text: 'Environment Checks', link: '/cli/environment-checks' },
            { text: 'Describe Command', link: '/cli/describe' },
            { text: 'Stateful Resources', link: '/cli/resources' },
            { text: 'Aspire Dashboard Integration', link: '/cli/aspire' }
          ]
        },
        {
          text: 'LINQ',
          collapsed: false,
          items: [
            { text: 'Dynamic LINQ Queries', link: '/linq/dynamic-query' }
          ]
        },
        {
          text: 'Similarity Search',
          collapsed: false,
          items: [
            { text: 'Vector & Hybrid Search', link: '/search/' }
          ]
        },
        {
          text: 'Configuration',
          collapsed: true,
          items: [
            { text: 'CritterStackDefaults', link: '/configuration/critter-stack-defaults' },
            { text: 'JasperFxOptions', link: '/configuration/jasperfx-options' },
            { text: 'Tenant Id Casing', link: '/configuration/tenant-id-case' },
            { text: 'Database Descriptors', link: '/configuration/database-descriptors' }
          ]
        },
        {
          text: 'Extension Methods',
          collapsed: true,
          items: [
            { text: 'Overview', link: '/extensions/' },
            { text: 'String Extensions', link: '/extensions/string-extensions' },
            { text: 'Enumerable Extensions', link: '/extensions/enumerable-extensions' },
            { text: 'Reflection Extensions', link: '/extensions/reflection-extensions' }
          ]
        },
        {
          text: 'Error Reference',
          collapsed: true,
          items: [
            { text: 'Overview', link: '/errors/' },
            { text: 'ConcurrencyException', link: '/errors/concurrency-exception' },
            { text: 'StreamLockedException', link: '/errors/stream-locked-exception' },
            { text: 'EventStreamUnexpectedMaxEventIdException', link: '/errors/event-stream-unexpected-max-event-id-exception' },
            { text: 'DcbConcurrencyException', link: '/errors/dcb-concurrency-exception' },
            { text: 'ExistingStreamIdCollisionException', link: '/errors/existing-stream-id-collision-exception' },
            { text: 'NonExistentStreamException', link: '/errors/non-existent-stream-exception' },
            { text: 'ArchivedStreamException', link: '/errors/archived-stream-exception' },
            { text: 'UnknownTenantIdException', link: '/errors/unknown-tenant-id-exception' },
            { text: 'DisabledTenantException', link: '/errors/disabled-tenant-exception' },
            { text: 'InvalidProjectionException', link: '/errors/invalid-projection-exception' },
            { text: 'ApplyEventException', link: '/errors/apply-event-exception' },
            { text: 'ProgressionProgressOutOfOrderException', link: '/errors/progression-progress-out-of-order-exception' },
            { text: 'UnknownEventTypeException', link: '/errors/unknown-event-type-exception' },
            { text: 'EventDeserializationFailureException', link: '/errors/event-deserialization-failure-exception' }
          ]
        },
        {
          text: 'Release Notes',
          collapsed: true,
          items: [
            { text: '1.26', link: '/release_notes/1.26' },
            { text: '1.25', link: '/release_notes/1.25' }
          ]
        },
        {
          text: 'Migration Guide',
          link: '/migration-guide'
        }
      ],

      socialLinks: [
        { icon: 'github', link: 'https://github.com/JasperFx/jasperfx' }
      ],

      editLink: {
        pattern: 'https://github.com/JasperFx/jasperfx/edit/main/docs/:path'
      },

      footer: {
        message: 'Released under the MIT License.',
        copyright: 'Copyright JasperFx Software'
      },

      search: {
        provider: 'local'
      }
    },

    markdown: {
      config: (md) => {
        md.use(blockEmbedPlugin)
      }
    },

    mermaid: {},
    mermaidPlugin: {
      class: 'mermaid'
    }
  })
)
