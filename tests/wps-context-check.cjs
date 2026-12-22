const vm = require('node:vm');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const source = fs.readFileSync('src/LabelPrintCounter.Windows/WpsBridge/Addin/main.js','utf8');
const env = {setInterval:()=>1};
vm.runInNewContext(source, env);
for(const [names,expected] of [
 [['A','B','C'],['A','B','C']],
 [['A','B',null],[]],
 [['A','B','B'],[]],
 [['B','C'],[]],
 [['A'],[]]
]){
 env.Application = { ActiveWorkbook:{ Name:'test.xlsx', ActiveSheet:{ Name:'A' } },
   ActiveWindow:{SelectedSheets:{Count:names.length,Item(i){if(!names[i-1])throw Error('missing');return {Name:names[i-1]}}}} };
 assert.deepEqual(Array.from(env.lpcReadContext().selectedSheets),expected);
}
console.log('WPS mock 5/5');