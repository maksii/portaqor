// The home page: docs/README.md, which GitHub shows as plain Markdown, with its parts wrapped so that the theme can lay them out.
//
//   <!--home:name--> ... <!--/home-->   a part that the website lays out
export const landing = text => text
  .replace(/<!--home:([a-z]+)-->/g, '<div class="home-$1">')
  .replace(/<!--\/home-->/g, '</div>');
