type Child = Element | string | Array<Child>;

interface Element {
  type: string | ((props: any) => Element);
  props: Record<string, unknown> | null;
  children: Array<Child>;
}

export function h(type: Element["type"], props: Element["props"], ...children: Array<Child>): Element {
  return { type, props, children };
}

export function render(child: Child): string {
  if (typeof child === "string") {
    return child;
  } else if (Array.isArray(child)) {
    return child.map(render).join("");
  } else if (typeof child.type === "function") {
    return render(child.type({ ...child.props, children: child.children }));
  }

  const attributes = Object.entries(child.props ?? {}).map(([name, value]) => ` ${name}="${value}"`);
  return `<${child.type}${attributes.join("")}>${render(child.children)}</${child.type}>`;
}
