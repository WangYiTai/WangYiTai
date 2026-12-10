-- Sample SQLite database schema and data
-- Run this script with sqlite3 or use a GUI tool to create a DB file:
-- Example: sqlite3 sample.db < sample_data.sql

PRAGMA foreign_keys = ON;

-- Customers table
CREATE TABLE IF NOT EXISTS Customers (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    Name TEXT NOT NULL,
    Email TEXT UNIQUE,
    CreatedAt DATETIME DEFAULT (datetime('now','localtime'))
);

-- Products table
CREATE TABLE IF NOT EXISTS Products (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    Name TEXT NOT NULL,
    Price REAL NOT NULL
);

-- Orders table
CREATE TABLE IF NOT EXISTS Orders (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    CustomerId INTEGER NOT NULL,
    OrderDate DATETIME DEFAULT (datetime('now','localtime')),
    Total REAL DEFAULT 0,
    FOREIGN KEY (CustomerId) REFERENCES Customers(Id) ON DELETE CASCADE
);

-- OrderItems table
CREATE TABLE IF NOT EXISTS OrderItems (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    OrderId INTEGER NOT NULL,
    ProductId INTEGER NOT NULL,
    Quantity INTEGER NOT NULL DEFAULT 1,
    UnitPrice REAL NOT NULL,
    FOREIGN KEY (OrderId) REFERENCES Orders(Id) ON DELETE CASCADE,
    FOREIGN KEY (ProductId) REFERENCES Products(Id)
);

-- Sample data
INSERT INTO Customers (Name, Email) VALUES
('Alice Chen', 'alice@example.com'),
('Bob Lin', 'bob@example.com'),
('Charlie Wang', 'charlie@example.com');

INSERT INTO Products (Name, Price) VALUES
('Notebook', 3.5),
('Pen', 1.2),
('Coffee', 2.75);

-- Sample orders
INSERT INTO Orders (CustomerId, Total) VALUES
(1, 10.25),
(2, 2.40);

INSERT INTO OrderItems (OrderId, ProductId, Quantity, UnitPrice) VALUES
(1, 1, 2, 3.5), -- 2 Notebooks
(1, 3, 1, 2.75),
(2, 2, 2, 1.2);

-- Update Orders.Total to match items
UPDATE Orders SET Total = (
  SELECT SUM(Quantity * UnitPrice) FROM OrderItems WHERE OrderItems.OrderId = Orders.Id
);
