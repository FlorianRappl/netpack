// Asks Node which of the given sources are valid: node check.cjs <file with a JSON array>
const { spawnSync } = require('child_process');
const fs = require('fs');
const vm = require('vm');

if (!vm.SourceTextModule) {
  const { stdout, stderr } = spawnSync(process.execPath, ['--experimental-vm-modules', '--no-warnings', '--stack-size=4000', ...process.argv.slice(1)], { encoding: 'utf8' });
  process.stdout.write(stdout);
  process.stderr.write(stderr);
} else {
  JSON.parse(fs.readFileSync(process.argv[2], 'utf8')).forEach((source, index) => {
    try {
      new vm.SourceTextModule(source);
    } catch (moduleError) {
      try {
        new vm.Script(source);
      } catch {
        console.log(`${index}: ${moduleError.message}`);
      }
    }
  });
}
