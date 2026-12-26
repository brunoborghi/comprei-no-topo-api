'use strict';
const fs = require('node:fs');
const path = require('node:path');
function render(raw) {
  const emails = [...new Set((raw || '').trim().toLowerCase().split(/[,;\s]+/))];
  if (!emails.length || !emails.every(email => /^[a-z0-9_.+%-]+@[a-z0-9.-]+\.[a-z]{2,}$/.test(email))) {
    throw new Error('Lista de e-mails vazia ou formato não aceito para as regras.');
  }
  const template = fs.readFileSync(path.join(__dirname,'named.rules'),'utf8');
  const result = template.replace("['__APPROVED_EMAILS__']", () => JSON.stringify(emails));
  if (result === template || result.includes('__APPROVED_EMAILS__')) throw new Error('Template de Rules inválido.');
  return result;
}
module.exports={render};
if (require.main === module) {
  fs.writeFileSync(path.join(__dirname,'named.rendered.rules'),render(process.env.ALLOWED_EMAILS),
    {flag:'wx',mode:0o600});
}
