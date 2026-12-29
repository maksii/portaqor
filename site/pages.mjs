// The website: which Markdown of the repository is which page, in the order of the menu. A page is a whole file, or with "from" and "to" the part
// of a file from one heading to before another. Titles and descriptions are what browsers and search engines show.

export const repository = 'https://github.com/maksii/portaqor';
export const website = new URL('https://maksii.github.io/portaqor/');

export const pageUrl = route => new URL(`${route}.html`.replace(/(^|\/)index\.html$/, '$1'), website).href;

const page = (route, source, menu, title, description, part = {}) => ({ route, source, menu, title, description, ...part });

export const sections = [
  {
    text: 'Start',
    pages: [
      page('index', 'docs/README.md', 'Home', 'A .NET backend for Power Pages and Power Apps',
        'Use the Power Pages OAuth 2.0 implicit grant flow to call external APIs. Connect Power Apps, Dataverse plug-ins and Power Automate to .NET jobs and live updates.',
        { front: ['pageClass: landing', 'sidebar: false', 'aside: false', 'prev: false', 'next: false', 'outline: false'] }),
      page('try', 'docs/guides/try.md', 'Try it locally', 'Run the sample portal with Docker',
        'Explore a service desk with two users, live updates and file imports. Run the portal and simulated Dataverse locally without a Microsoft account.'),
      page('tutorial', 'docs/guides/tutorial.md', 'Build your first service', 'Build a .NET service for Power Pages',
        'Build a case list, write an access rule and add a background job and a webhook. Test the service on a simulated portal.'),
      page('setup', 'docs/guides/installation.md', 'Connect your portal', 'Connect Power Pages to your .NET backend',
        'Configure the signing certificate, site settings, Dataverse application user and PostgreSQL. Make your first signed-in API call from a portal page.'),
      page('architecture', 'docs/architecture.md', 'How it works', 'How a Power Pages request reaches your service',
        'Follow a browser call through identity and access checks. See how your .NET handler calls an external API, works with Dataverse or does both.'),
    ],
  },
  {
    text: 'Guides',
    pages: [
      page('guides/index', 'docs/guides/README.md', 'All guides', 'Developer guides for Power Pages backends',
        'Find setup instructions, examples of .NET operations, jobs and webhooks, and procedures for running and maintaining your service.'),
      page('guides/implicit-grant', 'docs/guides/implicit-grant.md', 'OAuth implicit grant', 'Power Pages OAuth 2.0 implicit grant flow',
        'Call your own .NET API from Microsoft Power Pages with the OAuth 2.0 implicit grant flow. Verify the portal ID token and authorize the contact separately.'),
      page('guides/permissions', 'docs/guides/permissions.md', 'Permissions', 'Power Pages roles and table permissions',
        'Control which operations a contact can call and which Dataverse rows they can read or change. Diagnose denied requests.'),
      page('guides/jobs', 'docs/guides/jobs.md', 'Jobs', 'Background jobs in .NET',
        'Queue work from a portal page, report progress and skip completed steps on retry.'),
      page('guides/live-updates', 'docs/guides/live-updates.md', 'Live updates', 'Live updates on Power Pages',
        'Notify open pages when a row changes and let each contact read the updated data with their own permissions.'),
      page('guides/signalr', 'docs/guides/signalr.md', 'SignalR', 'SignalR for Power Pages live updates',
        'Choose the default HTTP stream or connect over WebSockets with SignalR. Run the hub locally or connect your host to Azure SignalR Service.'),
      page('guides/presence', 'docs/guides/presence.md', 'Active pages and forms', 'Active pages and forms on Power Pages',
        'Count the contacts following a form, find active pages and limit access to viewer identities.'),
      page('guides/browser-integration', 'docs/guides/browser-integration.md', 'Browser integration', 'Browser integration for Power Pages and code apps',
        'Use the classic browser script or the typed JavaScript module to load a form, handle updates and close subscriptions.'),
      page('guides/files', 'docs/guides/files.md', 'Files', 'Dataverse attachments and file imports',
        'Upload and download files on portal records, restrict access to private notes and pass a file to a background job.'),
      page('guides/integrations', 'docs/guides/integrations.md', 'Integrations', 'External APIs, webhooks and Power Automate',
        'Call external services from .NET handlers and receive events from Dataverse, Power Automate or other systems.'),
      page('guides/power-platform', 'docs/guides/power-platform.md', 'Power Platform', 'Start a .NET job from Power Platform',
        'Request an order review from a model-driven or canvas app through a Dataverse plug-in. Send a notice from Power Pages Server Logic.'),
      page('guides/operations', 'docs/guides/operations.md', 'Operations', 'Monitor and operate your backend',
        'Check service health, trace a failed call in the staff page and monitor logs, metrics and load.'),
      page('guides/certificates', 'docs/guides/certificate-replacement.md', 'Certificate replacement', 'Certificate and secret replacement',
        'Rotate a portal signing key, an application certificate or a shared secret. Check the new credential before removing the old one.'),
      page('guides/backup', 'docs/guides/backup-and-restore.md', 'Backup and restore', 'Back up and restore PostgreSQL',
        'Restore Portaqor data, check for work already completed in Dataverse and resume background jobs safely.'),
      page('guides/personal-data', 'docs/guides/personal-data.md', 'Personal data', 'Export and erase contact data',
        'Find records by Dataverse contact ID and use the backend commands to export or erase personal data across sites.'),
      page('guides/cost', 'docs/guides/cost.md', 'Cost', 'Estimate the cost of running a backend',
        'Use traffic and peak demand to estimate hosting costs and plan for Dataverse capacity.'),
    ],
  },
  {
    text: 'Deploy',
    pages: [
      page('deploy/containers', 'deploy/README.md', 'Containers', 'Run Portaqor in containers',
        'Run a .NET host and PostgreSQL with Docker Compose. Choose a container image and configure your deployment.'),
      page('deploy/azure', 'deploy/azure/README.md', 'Azure Container Apps', 'Deploy to Azure Container Apps',
        'Deploy the sample host with Bicep, Azure Database for PostgreSQL, Key Vault, managed identities and Application Insights.'),
      page('deploy/solution', 'deploy/dataverse-solution/README.md', 'Dataverse solution', 'Dataverse solution and security roles',
        'Import the Portaqor security roles into Dataverse and assign the roles your application users need.'),
      page('deploy/power-automate', 'deploy/power-automate/README.md', 'Power Automate', 'Power Automate custom connector',
        'Import the connector and send events from a Power Automate cloud flow to a registered backend handler.'),
    ],
  },
  {
    text: 'Reference',
    pages: [
      page('configuration', 'docs/contracts.md', 'Configuration', 'Backend configuration reference', 'Look up settings and defaults, command-line options and health endpoints.',
        { from: 'Configuration', to: 'HTTP API' }),
      page('reference/dotnet', 'docs/contracts.md', '.NET', '.NET API reference', 'Register operations, authorization rules, background jobs, live updates and integrations in your .NET host.',
        { to: 'Configuration' }),
      page('reference/http', 'docs/contracts.md', 'HTTP API', 'HTTP API reference', 'Look up endpoints, request headers, error codes, live events and version handling.', { from: 'HTTP API' }),
      page('reference/client', 'src/client/README.md', 'Browser client', 'JavaScript client for Power Pages', 'Call backend operations, track jobs, subscribe to live updates and handle errors in a portal page.'),
    ],
  },
  {
    text: 'Security',
    pages: [
      page('security/recommendations', 'docs/guides/security.md', 'Before you go live', 'Security checklist for deployment',
        'Review portal, backend and database settings before you make your service available to users.'),
      page('security/reporting', 'SECURITY.md', 'Report a vulnerability', 'Report a security vulnerability',
        'Report a suspected vulnerability privately through GitHub and find out which details to include.'),
    ],
  },
  {
    text: 'Performance',
    pages: [
      page('performance', 'docs/performance.md', 'Performance', 'Backend performance measurements',
        'Compare live Power Pages reads and SignalR delivery times with Azure capacity measurements using simulated Dataverse.'),
    ],
  },
  {
    text: 'Testing',
    pages: [
      page('testing/paqvilo', 'docs/guides/paqvilo.md', 'Testing with Paqvilo', 'Local testing with Paqvilo',
        'Set up a simulated portal and Dataverse and use them in your tests.'),
      page('guides/testing', 'docs/guides/testing.md', 'Test your application', 'Test a Power Pages backend in .NET',
        'Run operations, jobs and live updates against a fake portal and Dataverse in your own .NET tests.'),
    ],
  },
  {
    text: 'Help',
    pages: [
      page('troubleshooting', 'docs/guides/troubleshooting.md', 'Troubleshooting', 'Troubleshoot backend and portal errors',
        'Look up an error code, trace a request by reference number and check whether a timed-out save completed.'),
      page('upgrade', 'docs/guides/upgrade.md', 'Upgrade', 'Upgrade or roll back your deployment',
        'Plan a rolling upgrade across multiple instances, verify the new version and return to an earlier release if needed.'),
      page('changelog', 'CHANGELOG.md', 'Change log', 'Release history', 'Review changes by version before upgrading your .NET host or browser client.'),
      page('contributing', 'CONTRIBUTING.md', 'Contributing', 'Contribute to Portaqor',
        'Set up a development environment, run checks locally and prepare a pull request.'),
    ],
  },
];

export const pages = sections.flatMap(section => section.pages);
