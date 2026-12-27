// Keep the home page readable as ordinary Markdown on GitHub. The website lays out the marked sections
// and distinguishes a version in development from a release with a change log entry.
export function landing(text, project) {
  let label = 'Version';
  if (project && !project.released) label = 'In development';
  else if (project?.version.includes('-rc.')) label = 'Release candidate';
  else if (project?.version.includes('-')) label = 'Prerelease';
  return text
    .replace('Version <!--version-->', `${label} <!--version-->`)
    // Load the below-the-fold preview on approach. The main illustration is visible immediately.
    .replace('](images/landing-dashboard.webp)', '](images/landing-dashboard.webp){loading=lazy}')
    .replace(/<!--home:([a-z]+)-->/g, '<div class="home-$1">')
    .replace(/<!--\/home-->/g, '</div>');
}
