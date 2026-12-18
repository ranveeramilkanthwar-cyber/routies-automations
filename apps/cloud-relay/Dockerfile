FROM node:22-alpine
WORKDIR /app
COPY package.json ./
COPY packages/schema ./packages/schema
COPY apps/cloud-relay ./apps/cloud-relay
RUN npm install --workspaces --if-present && npm run build:schema && npm run build:cloud
EXPOSE 8787
CMD ["node", "apps/cloud-relay/dist/adapters/nodeServer.js"]
