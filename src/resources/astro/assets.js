// "astro:assets", i.e. images whose size is known and that are converted if they have to be.
// What the build has to do is part of their URL, which is a placeholder for the time being.

import { $$component, $$html, $$raw, $$spread, Html } from "netpack:astro";

const host = globalThis[Symbol.for("netpack:astro")];

/** What the import of an image provides. */
export function createImage(file) {
  const image = host.image(file);

  if (image.format !== "svg") {
    return image;
  }

  // This one can also be used like a component: <Logo width={24} />
  const component = $$component(async (_, Astro) => {
    const { svg, attributes } = host.svg(file);
    const { size, ...props } = Astro.props;
    return $$html`<svg${$$spread({ ...attributes, ...(size == null ? {} : { width: size, height: size }), ...props })}>${$$raw(svg)}</svg>`;
  }, "Svg");
  return Object.defineProperties(component, Object.getOwnPropertyDescriptors(image));
}

const isLocal = (src) => Boolean(src?.fsPath);

const getSource = async (src) => {
  const value = await src;
  return value?.default ?? value;
};

function getTarget(src, width, height) {
  const ratio = isLocal(src) ? src.width / src.height : undefined;

  if (width && !height && ratio) {
    return [width, Math.round(width / ratio)];
  }

  if (height && !width && ratio) {
    return [Math.round(height * ratio), height];
  }

  return width || height || !isLocal(src) ? [width, height] : [src.width, src.height];
}

const warnFormat = (src, format) => host.warn(`The image '${host.toName(src.fsPath)}' cannot be converted to '${format}', so it is not available in this format.`);

const toNumber = (value) => (value == null || value === "" ? undefined : Math.round(Number(value)));

export async function getImage(options) {
  const { src: input, width: w, height: h, format, quality, widths, densities, formats, layout, fit, position, inferSize, priority, ...attributes } = options;
  const src = await getSource(input);

  if (!src || (typeof src !== "string" && !src.src)) {
    throw new Error("The 'src' of an image has to be an imported file or a URL.");
  }

  const [width, height] = getTarget(src, toNumber(w), toNumber(h));

  if (!isLocal(src) && !(width && height) && typeof src === "string") {
    throw new Error(`The image '${src}' requires 'width' and 'height', as they are only known for those that are imported.`);
  }

  const result = {
    rawOptions: options,
    options: { ...options, src, width, height },
    src: typeof src === "string" ? src : src.src,
    srcSet: { values: [], attribute: "" },
    attributes: {
      ...attributes,
      width,
      height,
      loading: attributes.loading ?? (priority ? "eager" : "lazy"),
      decoding: attributes.decoding ?? (priority ? "sync" : "async"),
      ...(priority ? { fetchpriority: "high" } : {}),
    },
  };

  if (!isLocal(src)) {
    return result;
  }

  if (format && src.format !== "svg" && !host.canWrite(src, format)) {
    warnFormat(src, format);
  }

  const target = src.format === "svg" ? "svg" : (format ?? "webp");
  const toUrl = (width, height) => host.convert(src, { width, height, format: target });
  result.src = toUrl(width, height);

  const others = densities
    ? densities.map((density) => [Math.round(width * parseFloat(density)), `${parseFloat(density)}x`])
    : (widths ?? []).map((value) => [Number(value), `${value}w`]);

  if (src.format !== "svg") {
    // Making it larger does not improve anything.
    result.srcSet.values = others.map(([value, descriptor]) => {
      const actual = Math.min(value, src.width);
      return { url: toUrl(actual, Math.round((actual * height) / width)), descriptor, attributes: { type: `image/${target}` } };
    });
    result.srcSet.attribute = result.srcSet.values.map((m) => `${m.url} ${m.descriptor}`).join(", ");
  }

  return result;
}

function checkAlt({ alt, src }) {
  if (alt == null) {
    throw new Error(`The image '${src?.fsPath ?? src?.src ?? src}' requires the property 'alt'. It may be empty if the image is only a decoration.`);
  }
}

export const Image = $$component(async (_, Astro) => {
  checkAlt(Astro.props);
  const image = await getImage(Astro.props);
  const srcset = image.srcSet.attribute ? { srcset: image.srcSet.attribute } : {};
  return $$html`<img${$$spread({ src: image.src, ...srcset, ...image.attributes })}>`;
}, "Image");

export const Picture = $$component(async (_, Astro) => {
  const { formats = ["webp"], fallbackFormat, pictureAttributes = {}, ...props } = Astro.props;
  checkAlt(props);
  const src = await getSource(props.src);
  const scope = Object.fromEntries(Object.entries(props).filter(([key]) => key.startsWith("data-astro-cid")));
  const fallback = fallbackFormat ?? (["gif", "svg", "jpg", "jpeg"].includes(src?.format) ? src.format : "png");
  // One that cannot be written would be the same as the next one.
  const available = isLocal(src) && src.format !== "svg" ? formats.filter((format) => host.canWrite(src, format)) : [];

  if (isLocal(src) && src.format !== "svg") {
    formats.filter((format) => !available.includes(format)).forEach((format) => warnFormat(src, format));
  }

  const sources = await Promise.all(available.map((format) => getImage({ ...props, src, format })));
  const image = await getImage({ ...props, src, format: fallback });
  const srcset = image.srcSet.attribute ? { srcset: image.srcSet.attribute } : {};
  const toSource = (m, i) => new Html(`<source${$$spread({
    srcset: props.densities || (!props.densities && !props.widths) ? [m.src, m.srcSet.attribute].filter(Boolean).join(", ") : m.srcSet.attribute,
    type: `image/${available[i]}`,
    sizes: props.sizes,
  })}>`);
  return $$html`<picture${$$spread({ ...pictureAttributes, ...scope })}>${sources.map(toSource)}<img${$$spread({ src: image.src, ...srcset, ...image.attributes })}></picture>`;
}, "Picture");

export const inferRemoteSize = async (url) => {
  const response = await fetch(url);

  if (!response.ok) {
    throw new Error(`The size of the image '${url}' is not known, as the server responds with ${response.status}.`);
  }

  return host.measure(Buffer.from(await response.arrayBuffer()), url);
};

export const imageConfig = {};
