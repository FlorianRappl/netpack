import * as d3 from "d3";

const y = d3.scaleLinear().domain([0, d3.max([1, 2, 4])]).range([100, 0]);
const svg = d3.select("#root").append("svg");
svg.selectAll("rect").data([1, 2, 4]).join("rect").attr("y", y).attr("fill", d3.interpolateRgb("red", "blue")(0.5));
svg.append("path").attr("d", d3.line()([[0, 1], [2, 3]]));
console.log(document.getElementById("root").innerHTML);
