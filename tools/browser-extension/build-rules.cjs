// Gera extension/rules.json (bloqueio de rede, antes de a página carregar) a partir da mesma lista do guard.js.
// Uso: node build-rules.cjs
const fs = require('node:fs');
const path = require('node:path');
const guard = require('./extension/guard.js');

// Mesmo critério de isAdultHost: um rótulo inteiro do host (separado por . ou -) igual a um token.
const TOKENS = ['porn', 'porno', 'xxx', 'sex', 'sexo', 'hentai', 'nsfw', 'nudes', 'nude', 'adult', 'erotic', 'putaria', 'onlyfans'];
const TOKEN_REGEX = '^[a-z]+://([^/?#]*[.-])?(' + TOKENS.join('|') + ')([.-][^/?#]*)?(:[0-9]+)?([/?#]|$)';

function buildRules() {
    const frames = ['main_frame', 'sub_frame'];
    return [
        { id: 1, priority: 1, action: { type: 'block' }, condition: { requestDomains: guard.ADULT_HOSTS.slice(), resourceTypes: frames } },
        { id: 2, priority: 1, action: { type: 'block' }, condition: { regexFilter: TOKEN_REGEX, isUrlFilterCaseSensitive: false, resourceTypes: frames } }
    ];
}

if (require.main === module) {
    const out = path.join(__dirname, 'extension', 'rules.json');
    fs.writeFileSync(out, JSON.stringify(buildRules(), null, 2) + '\n');
    console.log('rules.json gerado:', out);
}

module.exports = { buildRules, TOKEN_REGEX, TOKENS };
