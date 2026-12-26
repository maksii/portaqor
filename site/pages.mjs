// The website: which Markdown of the repository is which page, in the order of the menu. A page is a whole file, or with "from" and "to" the part
// of a file from one heading to before another. Titles and descriptions are what browsers and search engines show.

export const repository = 'https://github.com/maksii/portaqor';

const page = (route, source, menu, title, description, part = {}) => ({ route, source, menu, title, description, ...part });

export const sections = [
  {
    text: 'Start',
    pages: [
      page('index', 'docs/README.md', 'Home', '.NET backend library for Power Pages',
        'Portaqor is a .NET library for the backend of a Power Pages site: permissions, jobs, live updates and files.',
        { front: ['pageClass: landing', 'sidebar: false', 'aside: false', 'prev: false', 'next: false', 'outline: false'] }),
      page('try', 'docs/guides/try.md', 'Try it', 'Try it locally', 'Run the sample portal on your computer, without a Microsoft account.'),
      page('setup', 'docs/guides/installation.md', 'Set it up', 'Set it up from zero', 'From an empty tenant to the first signed-in call on your portal.'),
      page('tutorial', 'docs/guides/tutorial.md', 'Tutorial', 'Build your first service', 'Build a service with an operation, a job and a page.'),
      page('architecture', 'docs/architecture.md', 'How it works', 'How it works', 'The parts of Portaqor and the path of a call.'),
    ],
  },
  {
    text: 'Guides',
    pages: [
      page('guides/index', 'docs/guides/README.md', 'All guides', 'Guides', 'Every guide of Portaqor and what you do there.'),
      page('guides/permissions', 'docs/guides/permissions.md', 'Permissions', 'Permissions', 'Decide who may see and change what.'),
      page('guides/jobs', 'docs/guides/jobs.md', 'Jobs', 'Jobs', 'Run work that goes on after the page is closed.'),
      page('guides/live-updates', 'docs/guides/live-updates.md', 'Live updates', 'Live updates', 'Tell open pages about changes.'),
      page('guides/files', 'docs/guides/files.md', 'Files', 'Files', 'Work with attachments of Dataverse and imported files.'),
      page('guides/integrations', 'docs/guides/integrations.md', 'Integrations', 'Integrations', 'Connect webhooks, Power Automate and other systems.'),
      page('guides/operations', 'docs/guides/operations.md', 'Operations', 'Operations', 'Health, logs, the staff page, metrics and load.'),
      page('guides/certificates', 'docs/guides/certificate-replacement.md', 'Certificate replacement', 'Certificate and secret replacement',
        'Replace a certificate or secret without failing calls.'),
      page('guides/backup', 'docs/guides/backup-and-restore.md', 'Backup and restore', 'Backup and restore', 'Back up the database and restore it.'),
      page('guides/personal-data', 'docs/guides/personal-data.md', 'Personal data', 'Personal data', 'What is stored about people, and how to export and erase it.'),
      page('guides/cost', 'docs/guides/cost.md', 'Cost', 'Cost', 'What you pay for when you run Portaqor.'),
    ],
  },
  {
    text: 'Deploy',
    pages: [
      page('deploy/containers', 'deploy/README.md', 'Containers', 'Run Portaqor in containers', 'The container image and the Compose files.'),
      page('deploy/azure', 'deploy/azure/README.md', 'Azure Container Apps', 'Deploy to Azure', 'Bicep templates for Azure Container Apps.'),
      page('deploy/solution', 'deploy/dataverse-solution/README.md', 'Dataverse solution', 'Dataverse solution', 'Import the security roles of Portaqor.'),
      page('deploy/power-automate', 'deploy/power-automate/README.md', 'Power Automate', 'Power Automate connector', 'Call your service from cloud flows.'),
    ],
  },
  {
    text: 'Reference',
    pages: [
      page('configuration', 'docs/contracts.md', 'Configuration', 'Configuration', 'Every setting with its default, the commands and the health addresses.',
        { from: 'Configuration', to: 'HTTP API' }),
      page('reference/dotnet', 'docs/contracts.md', '.NET', '.NET reference', 'What a host registers: operations, rules, jobs, live updates and other systems.',
        { to: 'Configuration' }),
      page('reference/http', 'docs/contracts.md', 'HTTP API', 'HTTP API', 'Addresses, headers, errors, the live stream and versions.', { from: 'HTTP API' }),
      page('reference/client', 'src/client/README.md', 'Browser client', 'Browser client', 'The script for portal pages: calls, jobs, live updates and errors.'),
    ],
  },
  {
    text: 'Security',
    pages: [
      page('security/recommendations', 'docs/guides/security.md', 'Before you go live', 'Security', 'What to do at the portal, the backend and the database.'),
      page('security/reporting', 'SECURITY.md', 'Report a vulnerability', 'Security policy', 'How to report a suspected vulnerability privately.'),
    ],
  },
  {
    text: 'Performance',
    pages: [
      page('performance', 'docs/performance.md', 'Performance', 'Performance', 'The minimum that you can expect from one instance.'),
    ],
  },
  {
    text: 'Local testing with Paqvilo',
    pages: [
      page('testing/paqvilo', 'docs/guides/paqvilo.md', 'Testing with Paqvilo', 'Local testing with Paqvilo',
        'Set up a simulated portal and Dataverse and use them in your tests.'),
    ],
  },
  {
    text: 'Help',
    pages: [
      page('troubleshooting', 'docs/guides/troubleshooting.md', 'Troubleshooting', 'Troubleshooting', 'What a symptom or error code means and what to do.'),
      page('upgrade', 'docs/guides/upgrade.md', 'Upgrade', 'Upgrade', 'Move to a new version without downtime, and go back.'),
      page('changelog', 'CHANGELOG.md', 'Change log', 'Change log', 'What each version contains.'),
      page('contributing', 'CONTRIBUTING.md', 'Contributing', 'Contributing', 'Build, test and change Portaqor.'),
    ],
  },
];

export const pages = sections.flatMap(section => section.pages);
