# The branded Google Chrome and Microsoft Edge, on top of Playwright's image. Built only for tests, never installed on a
# developer's machine:
#   docker build --platform linux/amd64 -t pq-browser-branded:1.66.1 -f tests/browser/branded.Dockerfile tests/browser
# Both packages come from their makers' own package servers. Their files are only unpacked: the scripts of the packages would
# register desktop menus with xdg-utils, which a browser under test never needs, and nothing is taken from another server.
ARG PLAYWRIGHT_VERSION=1.66.1
FROM mcr.microsoft.com/playwright:v${PLAYWRIGHT_VERSION}-noble
RUN set -eu; \
  curl -fsSL -o /tmp/chrome.deb https://dl.google.com/linux/direct/google-chrome-stable_current_amd64.deb; \
  edge=https://packages.microsoft.com/repos/edge; \
  file=$(curl -fsSL $edge/dists/stable/main/binary-amd64/Packages | awk '$1 == "Package:" { p = $2 } p == "microsoft-edge-stable" && $1 == "Filename:" { print $2 }' | sort -V | tail -1); \
  curl -fsSL -o /tmp/edge.deb "$edge/$file"; \
  dpkg-deb --extract /tmp/chrome.deb /; dpkg-deb --extract /tmp/edge.deb /; \
  rm /tmp/chrome.deb /tmp/edge.deb; \
  /opt/google/chrome/chrome --version; /opt/microsoft/msedge/msedge --version
