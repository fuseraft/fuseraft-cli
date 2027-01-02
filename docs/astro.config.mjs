// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
import { satteri } from '@astrojs/markdown-satteri';

// Pages link to each other as `page.md#section`, which also works when browsing docs/ on GitHub.
// On the site, those become `/fuseraft-cli/page/#section`.
const base = '/fuseraft-cli';

const pageLinks = {
	name: 'page-links',
	link(node, ctx) {
		const m = /^([a-z0-9-]+)\.mdx?(#.*)?$/.exec(node.url);
		if (m) ctx.setProperty(node, 'url', m[1] === 'index' ? `${base}/${m[2] ?? ''}` : `${base}/${m[1]}/${m[2] ?? ''}`);
	},
};

export default defineConfig({
	site: 'https://fuseraft.ai',
	base,
	markdown: { processor: satteri({ mdastPlugins: [pageLinks] }) },
	integrations: [
		starlight({
			title: 'fuseraft',
			description: 'A model-agnostic coding agent for the terminal that scales into multi-agent pipelines, built on Microsoft Agent Framework.',
			logo: { src: './src/assets/logo.svg' },
			favicon: '/favicon.svg',
			social: [{ icon: 'github', label: 'GitHub', href: 'https://github.com/fuseraft/fuseraft-cli' }],
			editLink: { baseUrl: 'https://github.com/fuseraft/fuseraft-cli/edit/main/docs/' },
			lastUpdated: true,
			// The pages live in docs/ itself rather than src/content/docs/ (see src/content.config.ts).
			markdown: { processedDirs: ['./'] },
			customCss: ['./src/styles/custom.css'],
			sidebar: [
				{
					label: 'Start here',
					items: [
						{ label: 'Getting Started', link: '/getting-started/' },
						{ label: 'Your First Hour', link: '/first-hour/' },
						{ label: 'REPL', link: '/repl/' },
						{ label: 'Serve (Daemon Mode)', link: '/serve/' },
						{ label: 'Editors (ACP)', link: '/acp/' },
						{ label: 'Writing Tasks', link: '/writing-tasks/' },
						{ label: 'Examples', link: '/examples/' },
					],
				},
				{
					label: 'VS Code extension',
					items: [
						{ label: 'Overview', link: '/vscode/' },
						{ label: 'Setup & Providers', link: '/vscode-setup/' },
						{ label: 'Chat Panel', link: '/vscode-chat/' },
						{ label: 'Reference', link: '/vscode-reference/' },
					],
				},
				{
					label: 'Agent teams',
					items: [
						{ label: 'Configuration', link: '/configuration/' },
						{ label: 'Templates', link: '/templates/' },
						{ label: 'Models & Providers', link: '/models/' },
						{ label: 'Flows', link: '/strategies/' },
						{ label: 'Gates', link: '/validators/' },
						{ label: 'Harness Engineering', link: '/harness-engineering/' },
						{ label: 'Spec-Driven Development', link: '/spec-driven/' },
						{ label: 'Subagents', link: '/subagents/' },
						{ label: 'Bots & Crews', link: '/bots/' },
					],
				},
				{
					label: 'Tools & extensions',
					items: [
						{ label: 'Plugins', link: '/plugins/' },
						{ label: 'Skills', link: '/skills/' },
						{ label: 'Extensions', link: '/extensions/' },
						{ label: 'MCP', link: '/mcp/' },
						{ label: 'Browser Testing', link: '/browser/' },
						{ label: 'Wire Protocol', link: '/protocol/' },
					],
				},
				{
					label: 'Sessions & context',
					items: [
						{ label: 'Sessions', link: '/sessions/' },
						{ label: 'Context Management', link: '/context-management/' },
						{ label: 'Context Store', link: '/context-store/' },
					],
				},
				{
					label: 'Safety & quality',
					items: [
						{ label: 'Security & Sandbox', link: '/security/' },
						{ label: 'Shell in a Container', link: '/shell-container/' },
						{ label: 'Governance', link: '/governance/' },
						{ label: 'Governing Other Agents', link: '/external-agents/' },
						{ label: 'Evals', link: '/evals/' },
					],
				},
				{
					label: 'Reference',
					items: [
						{ label: 'CLI Reference', link: '/cli-reference/' },
						{ label: 'Variables & Special Strings', link: '/variables/' },
						{ label: 'Scripting & Automation', link: '/scripting/' },
						{ label: 'Design', link: '/design/' },
						{ label: 'Concurrent Team Runs', link: '/concurrency/' },
					],
				},
			],
		}),
	],
});
