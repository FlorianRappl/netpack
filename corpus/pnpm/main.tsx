import { useState } from "react";
import { createRoot } from "react-dom/client";
import { Alert, Button, ConfigProvider, DatePicker, Table } from "antd";

function App() {
  const [rows, setRows] = useState([{ key: 1, name: "one" }]);

  return (
    <ConfigProvider theme={{ token: { colorPrimary: "#123456" } }}>
      <Button id="add" type="primary" onClick={() => setRows([...rows, { key: 2, name: "two" }])}>Add</Button>
      <DatePicker placeholder="When" />
      <Table dataSource={rows} columns={[{ title: "Name", dataIndex: "name" }]} pagination={false} />
      {rows.length > 1 && <Alert message="Done" />}
    </ConfigProvider>
  );
}

createRoot(document.getElementById("root")!).render(<App />);
