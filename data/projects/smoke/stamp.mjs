export default ({ files }) => ({
  files: files.map(({ name, text }) => ({ name, text: `${text}\nconsole.log("stamped ✓");\n` })),
});
