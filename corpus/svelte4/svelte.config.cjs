module.exports = {
  preprocess: {
    markup: ({ content }) => ({ code: content.replace("%NAME%", "preprocessed") }),
  },
};
